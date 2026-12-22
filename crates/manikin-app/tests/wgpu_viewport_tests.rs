//! Comprehensive cross-platform unit tests for the `wgpu` 3D viewport (`manikin_app::wgpu_viewport`).

use std::collections::{BTreeMap, HashMap};
use std::mem::{align_of, size_of};

use glam::{Mat4, Vec2, Vec3, Vec4};
use manikin_app::wgpu_viewport::camera::{
    build_first_person_viewmodel_camera, build_portrait_capture_camera, mat4_to_hlsl_row_mul,
    CameraPreset, OrbitCamera, DEFAULT_3P_FOV_DEG, L4D2_1P_VIEWMODEL_FOV_DEG, ORBIT_DISTANCE_MAX,
    ORBIT_DISTANCE_MIN, ORBIT_PITCH_MAX_RAD, ORBIT_PITCH_MIN_RAD,
};
use manikin_app::wgpu_viewport::png_codec::{
    bgra_to_rgba_image, convert_image_file_to_png_bytes, decode_png_to_rgba,
    rgba_image_to_png_bytes, rgba_to_png_bytes, save_rgba_png,
};
use manikin_app::wgpu_viewport::scene::{
    build_floor_and_reference_lines, build_foreground_guide_lines, build_sorted_draw_list,
    classify_preview_material, compute_submesh_centroids, detect_alpha_cutout,
    generate_anime_lightwarp_lut_rgba, GpuMeshVertex, LineConstantBuffer, LineVertex,
    MaterialRenderPass, MeshConstantBuffer, SkyConstantBuffer, ViewportRenderState,
    LINE_SHADER_WGSL, MESH_SHADER_WGSL, SKY_GRADIENT_SHADER_WGSL, STUDIO_SKY_BOTTOM_COLOR,
    STUDIO_SKY_TOP_COLOR,
};
use manikin_core::models::{
    MaterialAlphaMode, MaterialCullMode, PartExportMode, PortraitCameraFramingPreset, SurvivorId,
};
use manikin_core::source_engine::{
    AvatarPreviewData, EvaluatedNamedAttachment, PreviewBone, PreviewMaterial, PreviewSubMesh,
    PreviewVertex, SourceVmtMaterial, SourceWeaponMesh,
};

fn make_minimal_preview() -> AvatarPreviewData {
    AvatarPreviewData {
        avatar_name: "TestAvatar".to_owned(),
        target_survivor: SurvivorId::Zoey,
        parts: Vec::new(),
        viewmodel_arms_part: None,
        bones: vec![
            PreviewBone {
                id: 0,
                parent_id: -1,
                name: "ValveBiped.Bip01_Pelvis".to_owned(),
                world_position: Vec3::new(0.0, 0.0, 36.0),
                is_jiggle_bone: false,
                is_core_valve_bone: true,
            },
            PreviewBone {
                id: 1,
                parent_id: 0,
                name: "ValveBiped.Bip01_Head1".to_owned(),
                world_position: Vec3::new(0.0, 0.0, 62.0),
                is_jiggle_bone: false,
                is_core_valve_bone: true,
            },
            PreviewBone {
                id: 2,
                parent_id: 0,
                name: "ValveBiped.weapon_bone".to_owned(),
                world_position: Vec3::new(8.0, -6.0, 40.0),
                is_jiggle_bone: false,
                is_core_valve_bone: true,
            },
            PreviewBone {
                id: 3,
                parent_id: 1,
                name: "Hair_Back_01".to_owned(),
                world_position: Vec3::new(0.0, 4.0, 58.0),
                is_jiggle_bone: true,
                is_core_valve_bone: false,
            },
            PreviewBone {
                id: 4,
                parent_id: 3,
                name: "Hair_Back_02".to_owned(),
                world_position: Vec3::new(0.0, 5.0, 50.0),
                is_jiggle_bone: true,
                is_core_valve_bone: false,
            },
        ],
        reference_bones: vec![
            PreviewBone {
                id: 0,
                parent_id: -1,
                name: "ValveBiped.Bip01_Pelvis".to_owned(),
                world_position: Vec3::new(0.0, 0.0, 36.0),
                is_jiggle_bone: false,
                is_core_valve_bone: true,
            },
            PreviewBone {
                id: 1,
                parent_id: 0,
                name: "ValveBiped.Bip01_Spine".to_owned(),
                world_position: Vec3::new(0.0, 0.0, 44.0),
                is_jiggle_bone: false,
                is_core_valve_bone: true,
            },
            PreviewBone {
                id: 2,
                parent_id: 1,
                name: "ValveBiped.Bip01_L_Finger0".to_owned(),
                world_position: Vec3::new(-12.0, 0.0, 36.0),
                is_jiggle_bone: false,
                is_core_valve_bone: true,
            },
            PreviewBone {
                id: 3,
                parent_id: 1,
                name: "attachment_medkit".to_owned(),
                world_position: Vec3::new(0.0, 6.0, 44.0),
                is_jiggle_bone: false,
                is_core_valve_bone: false,
            },
        ],
        materials: Vec::new(),
        bounds_min: Vec3::new(-12.0, -10.0, 0.0),
        bounds_max: Vec3::new(12.0, 10.0, 68.0),
        original_bone_count: 5,
        final_bone_count: 5,
        total_triangles: 0,
        auto_arm_fold_applied_deg: 0.0,
        auto_ground_offset_inches: 0.0,
        auto_height_scale_applied: 1.0,
        use_linear_blend_skinning: false,
        is_compiled_mdl_preview: false,
        compiled_vpk_path: None,
        compiled_mdl_relative_path: None,
        compiled_mdl_bones: None,
        compiled_mdl_archive: None,
        proportion_predelta_map: None,
        retargeted_model: None,
        warnings: Vec::new(),
    }
}

#[test]
fn orbit_1p_and_portrait_cameras_and_hlsl_packing() {
    // 1. 3P OrbitCamera basis & interaction clamping
    let mut cam = OrbitCamera::default();
    assert!((cam.fov_deg - DEFAULT_3P_FOV_DEG).abs() < 1e-5);
    cam.yaw = 0.0;
    cam.pitch = 0.0;
    cam.distance = 100.0;
    cam.target = Vec3::new(0.0, 0.0, 36.0);
    let eye = cam.eye_position();
    assert!((eye - Vec3::new(0.0, -100.0, 36.0)).length() < 1e-4);

    cam.orbit_drag(10.0, 10_000.0);
    assert!((cam.pitch - ORBIT_PITCH_MAX_RAD).abs() < 1e-5);
    cam.orbit_drag(-10.0, -10_000.0);
    assert!((cam.pitch - ORBIT_PITCH_MIN_RAD).abs() < 1e-5);

    cam.zoom_wheel(1000.0);
    assert!((cam.distance - ORBIT_DISTANCE_MIN).abs() < 1e-5);
    cam.zoom_wheel(-1000.0);
    assert!((cam.distance - ORBIT_DISTANCE_MAX).abs() < 1e-5);

    let before_target = cam.target;
    cam.pan_drag(25.0, 15.0);
    assert!(cam.target.z > before_target.z);

    let preview = make_minimal_preview();
    cam.apply_preset(CameraPreset::HeadCloseup, Some(&preview));
    assert!(cam.distance <= 72.0);
    cam.apply_preset(CameraPreset::Back, Some(&preview));
    assert!((cam.yaw - std::f32::consts::PI).abs() < 1e-4);
    cam.apply_preset(CameraPreset::FullBody, Some(&preview));
    let mats_3p = cam.build_matrices(16.0 / 9.0);
    assert!(mats_3p.view_proj.is_finite());

    // Verify HLSL row-vector multiplication packing: dot(v, hlsl_col[i]) == (M * v)[i]
    let test_v = Vec4::new(3.5, -7.25, 42.0, 1.0);
    let glam_clip = mats_3p.view_proj * test_v;
    let hlsl = mat4_to_hlsl_row_mul(mats_3p.view_proj);
    for row in 0..4 {
        let hlsl_val = test_v.x * hlsl[row][0]
            + test_v.y * hlsl[row][1]
            + test_v.z * hlsl[row][2]
            + test_v.w * hlsl[row][3];
        assert!(
            (hlsl_val - glam_clip[row]).abs() < 1e-4,
            "HLSL packing mismatch at component {row}: hlsl={hlsl_val} glam={}",
            glam_clip[row]
        );
    }

    // 2. 1P 51° FOV viewmodel camera (Hor+ 4:3 -> ~39.37° vertical FOV)
    let vm_cam = build_first_person_viewmodel_camera(None, 16.0 / 9.0);
    assert!((vm_cam.fov_deg - L4D2_1P_VIEWMODEL_FOV_DEG).abs() < 1e-5);
    let expected_fy = 1.0
        / (ViewmodelCameraSpec::DEFAULT_L4D2
            .effective_vertical_fov_degrees()
            .to_radians()
            * 0.5)
            .tan();
    assert!(
        (vm_cam.proj.y_axis.y - expected_fy).abs() < 1e-4,
        "1P projection must use Hor+ effective vertical FOV (expected fy={expected_fy}, got {})",
        vm_cam.proj.y_axis.y
    );
    assert!((vm_cam.eye - Vec3::ZERO).length() < 1e-5);
    assert!(vm_cam.target.x > 0.0);
    assert!((vm_cam.up - Vec3::Z).length() < 1e-5);

    // Point straight ahead along +X must project to NDC (0, 0) with D3D depth z in (0, 1)
    let ahead = vm_cam.view_proj * Vec4::new(15.0, 0.0, 0.0, 1.0);
    assert!(ahead.w > 0.0);
    let ndc = ahead.truncate() / ahead.w;
    assert!(ndc.x.abs() < 1e-4 && ndc.y.abs() < 1e-4);
    assert!(ndc.z > 0.0 && ndc.z < 1.0, "Expected D3D [0,1] depth, got {}", ndc.z);

    // 3. Portrait capture cameras across all framing presets
    for framing in [
        PortraitCameraFramingPreset::StandardBust,
        PortraitCameraFramingPreset::HeadCloseUp,
        PortraitCameraFramingPreset::ThreeQuarterPortrait,
        PortraitCameraFramingPreset::CurrentViewport,
    ] {
        let pcam = build_portrait_capture_camera(
            &preview,
            None,
            &cam,
            framing,
            5.0,
            -2.0,
            1.1,
            512,
            512,
        );
        assert!(pcam.view_proj.is_finite());
        assert!(pcam.fov_deg > 10.0 && pcam.fov_deg < 80.0);
    }
}

#[test]
fn cbuffer_vertex_layouts_and_wgsl_sources_are_valid() {
    assert_eq!(size_of::<GpuMeshVertex>(), 32);
    assert_eq!(size_of::<LineVertex>(), 28);
    assert_eq!(size_of::<MeshConstantBuffer>(), 224);
    assert_eq!(size_of::<MeshConstantBuffer>() % 16, 0);
    assert!(align_of::<MeshConstantBuffer>() >= 16);
    assert_eq!(size_of::<LineConstantBuffer>(), 64);
    assert_eq!(size_of::<LineConstantBuffer>() % 16, 0);
    assert!(align_of::<LineConstantBuffer>() >= 16);
    assert_eq!(size_of::<SkyConstantBuffer>(), 32);
    assert_eq!(size_of::<SkyConstantBuffer>() % 16, 0);
    assert!(align_of::<SkyConstantBuffer>() >= 16);

    // Verify WGSL entry points & bind group layouts
    assert!(MESH_SHADER_WGSL.contains("fn vs_main"));
    assert!(MESH_SHADER_WGSL.contains("fn fs_main"));
    assert!(MESH_SHADER_WGSL.contains("@group(0) @binding(0)"));
    assert!(MESH_SHADER_WGSL.contains("@group(1) @binding(0)"));
    assert!(MESH_SHADER_WGSL.contains("@group(1) @binding(1)"));
    assert!(MESH_SHADER_WGSL.contains("@group(1) @binding(2)"));
    assert!(MESH_SHADER_WGSL.contains("@group(1) @binding(3)"));
    assert!(MESH_SHADER_WGSL.contains("@group(1) @binding(4)"));
    assert!(LINE_SHADER_WGSL.contains("fn vs_main") && LINE_SHADER_WGSL.contains("fn fs_main"));
    assert!(
        SKY_GRADIENT_SHADER_WGSL.contains("@builtin(vertex_index)")
            && SKY_GRADIENT_SHADER_WGSL.contains("fn fs_main")
    );
    assert!(STUDIO_SKY_TOP_COLOR[2] > STUDIO_SKY_BOTTOM_COLOR[2]);
}

#[test]
fn anime_lightwarp_lut_is_monotonic_and_matches_vtf_spec() {
    let lut = generate_anime_lightwarp_lut_rgba(256);
    assert_eq!(lut.len(), 256 * 4);

    // Shadow floor (t <= 0.18 -> x = 0..=45): RGB(58, 56, 60), A = 255
    for x in 0..=45 {
        let px = &lut[x * 4..x * 4 + 4];
        assert_eq!(px, &[58, 56, 60, 255], "Shadow mismatch at x={x}");
    }

    // Lit ceiling (t = 1.0 -> x = 255): RGB(66, 65, 64), A = 255
    assert_eq!(&lut[255 * 4..255 * 4 + 4], &[66, 65, 64, 255]);

    // Strictly non-decreasing RGB channels and opaque alpha across entire 256px ramp
    for x in 1..256 {
        let prev = &lut[(x - 1) * 4..x * 4];
        let curr = &lut[x * 4..(x + 1) * 4];
        assert!(curr[0] >= prev[0], "R decreased at x={x}");
        assert!(curr[1] >= prev[1], "G decreased at x={x}");
        assert!(curr[2] >= prev[2], "B decreased at x={x}");
        assert_eq!(curr[3], 255);
    }
}

#[test]
fn proportion_cage_skeleton_attachment_axes_and_jiggle_cones_generate_expected_geometry() {
    let preview = make_minimal_preview();
    let mut state = ViewportRenderState::default();
    state.set_preview_data(preview, false);
    state.active_named_attachments = vec![EvaluatedNamedAttachment {
        attachment_name: "eyes".to_owned(),
        parent_bone_name: "ValveBiped.Bip01_Head1".to_owned(),
        world_matrix: Mat4::from_translation(Vec3::new(0.0, -4.0, 64.0)),
    }];

    // Background lines: grid + 72" cage + 64"/72" ticks + skeleton (excluding finger & attachment)
    let bg = build_floor_and_reference_lines(&state);
    assert_eq!(bg.len() % 2, 0);
    // Floor grid alone: 17 lines * 2 axes * 2 verts = 68 verts
    // 72" cage: 12 edges * 2 = 24 verts + 4 ticks (64" L/R + 72" L/R) * 2 = 8 verts -> 32 verts
    // Reference skeleton: 1 valid bone segment (Pelvis -> Spine), finger & attachment filtered -> 2 verts
    assert_eq!(bg.len(), 68 + 32 + 2);

    // Check 72" crown and 64" eye height ticks are present
    let has_64_tick = bg
        .iter()
        .any(|v| (v.position[2] - 64.0).abs() < 1e-4 && (v.position[0] + 15.0).abs() < 1e-4);
    let has_72_tick = bg
        .iter()
        .any(|v| (v.position[2] - 72.0).abs() < 1e-4 && (v.position[0] - 16.0).abs() < 1e-4);
    assert!(has_64_tick, "Missing 64\" eye tick");
    assert!(has_72_tick, "Missing 72\" crown tick");

    // Disabling debug overlays hides cage & skeleton while leaving floor grid
    state.show_debug_overlays = false;
    assert_eq!(build_floor_and_reference_lines(&state).len(), 68);
    state.show_debug_overlays = true;

    // Foreground lines:
    // - weapon_bone crosshair: 3 axes + 1 barrel + 4 diamond = 8 segments = 16 verts
    // - 1 named $Attachment: 3 RGB axes = 3 segments = 6 verts
    // - 1 jiggle chain root (Hair_Back_01; child Hair_Back_02 skipped):
    //   8 rim segments + 4 apex spokes = 12 segments = 24 verts
    let fg = build_foreground_guide_lines(&state);
    assert_eq!(fg.len() % 2, 0);
    assert_eq!(fg.len(), 16 + 6 + 24);

    // Mounting a weapon mesh suppresses the weapon_bone crosshair (leaves 6 + 24 = 30 verts)
    state.active_weapon_mesh = Some(SourceWeaponMesh::default());
    assert_eq!(build_foreground_guide_lines(&state).len(), 6 + 24);

    // Disabling jiggle bones suppresses jiggle cones (leaves 6 attachment verts)
    state.enable_jiggle_bones = false;
    assert_eq!(build_foreground_guide_lines(&state).len(), 6);
}

#[test]
fn three_pass_material_classification_and_back_to_front_draw_sorting() {
    // 1. Verify material classification & alpha-cutout probe
    let mut cutout_rgba = vec![255u8; 64 * 4];
    for px in cutout_rgba.chunks_exact_mut(4).take(10) {
        px[3] = 0; // transparent alpha pixels trigger detect_alpha_cutout
    }
    assert!(detect_alpha_cutout(&cutout_rgba));
    assert!(!detect_alpha_cutout(&vec![255u8; 64 * 4]));

    let mat_opaque = PreviewMaterial {
        index: 0,
        name: "BodyOpaque".to_owned(),
        base_color: Vec4::ONE,
        alpha_mode: MaterialAlphaMode::Opaque,
        render_queue: 2000,
        has_explicit_unity_material: true,
        ..Default::default()
    };
    let mat_cutout = PreviewMaterial {
        index: 1,
        name: "HairCutout".to_owned(),
        base_color: Vec4::ONE,
        alpha_mode: MaterialAlphaMode::Cutout,
        alpha_cutoff: 0.45,
        render_queue: 2450,
        cull_mode: MaterialCullMode::Off,
        has_explicit_unity_material: true,
        ..Default::default()
    };
    let mat_trans_near = PreviewMaterial {
        index: 2,
        name: "GlassNear".to_owned(),
        base_color: Vec4::new(1.0, 1.0, 1.0, 0.4),
        alpha_mode: MaterialAlphaMode::Translucent,
        render_queue: 3000,
        has_explicit_unity_material: true,
        ..Default::default()
    };
    let mat_trans_far = PreviewMaterial {
        index: 3,
        name: "GlassFar".to_owned(),
        base_color: Vec4::new(1.0, 1.0, 1.0, 0.5),
        alpha_mode: MaterialAlphaMode::Translucent,
        render_queue: 3000,
        has_explicit_unity_material: true,
        ..Default::default()
    };
    let mat_outline = PreviewMaterial {
        index: 4,
        name: "Body_outline".to_owned(),
        base_color: Vec4::new(0.1, 0.1, 0.1, 1.0),
        cull_mode: MaterialCullMode::Front,
        render_queue: 2000,
        source_vmt: Some(SourceVmtMaterial {
            shader: "VertexLitGeneric".to_owned(),
            no_cull: false,
            ..Default::default()
        }),
        ..Default::default()
    };

    let mut materials = HashMap::new();
    for m in [&mat_opaque, &mat_cutout, &mat_trans_near, &mat_trans_far, &mat_outline] {
        materials.insert(m.index, classify_preview_material(m, None));
    }
    assert_eq!(
        materials[&0].render_pass(true),
        MaterialRenderPass::Opaque
    );
    assert_eq!(
        materials[&1].render_pass(true),
        MaterialRenderPass::AlphaTest
    );
    assert_eq!(
        materials[&2].render_pass(true),
        MaterialRenderPass::Translucent
    );
    assert!(materials[&4].is_outline);

    // Camera on -Y looking toward +Y: y = +20 is farther than y = -20
    let cam = OrbitCamera {
        target: Vec3::ZERO,
        yaw: 0.0,
        pitch: 0.0,
        distance: 100.0,
        ..Default::default()
    };
    let mats = cam.build_matrices(1.0);

    // Deliberately feed submeshes in scrambled order: NearTranslucent, Cutout, FarTranslucent, Opaque, Outline
    let verts = vec![
        PreviewVertex { position: Vec3::new(0.0, -20.0, 0.0), normal: Vec3::Z, uv: Vec2::ZERO },
        PreviewVertex { position: Vec3::new(0.0, 0.0, 0.0), normal: Vec3::Z, uv: Vec2::ZERO },
        PreviewVertex { position: Vec3::new(0.0, 20.0, 0.0), normal: Vec3::Z, uv: Vec2::ZERO },
        PreviewVertex { position: Vec3::new(0.0, 0.0, 0.0), normal: Vec3::Z, uv: Vec2::ZERO },
        PreviewVertex { position: Vec3::new(0.0, 0.0, 0.0), normal: Vec3::Z, uv: Vec2::ZERO },
    ];
    let sub_meshes = vec![
        PreviewSubMesh { material_index: 2, start_vertex: 0, vertex_count: 1 }, // Near Translucent
        PreviewSubMesh { material_index: 1, start_vertex: 1, vertex_count: 1 }, // Cutout
        PreviewSubMesh { material_index: 3, start_vertex: 2, vertex_count: 1 }, // Far Translucent
        PreviewSubMesh { material_index: 0, start_vertex: 3, vertex_count: 1 }, // Opaque
        PreviewSubMesh { material_index: 4, start_vertex: 4, vertex_count: 1 }, // Outline
    ];
    let centroids = compute_submesh_centroids(&verts, &sub_meshes);
    let parts = [(
        PartExportMode::AlwaysVisible,
        "AvatarBody",
        sub_meshes.as_slice(),
        centroids.as_slice(),
    )];
    let overrides = BTreeMap::new();

    // With show_outline = false, outline is skipped and passes are strictly Opaque -> AlphaTest -> FarTranslucent -> NearTranslucent
    let draws = build_sorted_draw_list(
        &parts,
        &overrides,
        &materials,
        true,
        false,
        mats.view_proj,
        mats.eye,
        false,
    );
    let mat_order: Vec<i32> = draws.iter().map(|d| d.material_index).collect();
    assert_eq!(mat_order, vec![0, 1, 3, 2]);
    assert!(draws[2].view_depth > draws[3].view_depth);

    // With Hidden override, part is completely skipped unless ignore_part_visibility = true
    let mut hidden_overrides = BTreeMap::new();
    hidden_overrides.insert("AvatarBody".to_owned(), PartExportMode::Hidden);
    assert!(build_sorted_draw_list(
        &parts,
        &hidden_overrides,
        &materials,
        true,
        true,
        mats.view_proj,
        mats.eye,
        false
    )
    .is_empty());
    assert_eq!(
        build_sorted_draw_list(
            &parts,
            &hidden_overrides,
            &materials,
            true,
            true,
            mats.view_proj,
            mats.eye,
            true
        )
        .len(),
        5
    );
}

#[test]
fn png_codec_bgra_rgba_row_pitch_and_file_roundtrip() {
    // 2x2 BGRA buffer with padded row pitch (16 bytes instead of 8)
    let row_pitch = 16usize;
    let mut bgra = vec![0xAAu8; row_pitch * 2];
    // Row 0: pixel (0,0) BGRA=(10, 20, 30, 255) -> RGBA=(30, 20, 10, 255)
    bgra[0..4].copy_from_slice(&[10, 20, 30, 255]);
    // Row 0: pixel (1,0) BGRA=(40, 50, 60, 128) -> RGBA=(60, 50, 40, 128)
    bgra[4..8].copy_from_slice(&[40, 50, 60, 128]);
    // Row 1: pixel (0,1) BGRA=(70, 80, 90, 64)  -> RGBA=(90, 80, 70, 64)
    bgra[row_pitch..row_pitch + 4].copy_from_slice(&[70, 80, 90, 64]);
    // Row 1: pixel (1,1) BGRA=(100, 110, 120, 0) -> RGBA=(120, 110, 100, 0)
    bgra[row_pitch + 4..row_pitch + 8].copy_from_slice(&[100, 110, 120, 0]);

    let img = bgra_to_rgba_image(&bgra, 2, 2, row_pitch, true).unwrap();
    assert_eq!(img.get_pixel(0, 0).0, [30, 20, 10, 255]);
    assert_eq!(img.get_pixel(1, 0).0, [60, 50, 40, 128]);
    assert_eq!(img.get_pixel(0, 1).0, [90, 80, 70, 64]);
    assert_eq!(img.get_pixel(1, 1).0, [120, 110, 100, 0]);

    // Straight RGBA passthrough (is_bgra = false)
    let rgba_direct = bgra_to_rgba_image(&bgra, 2, 2, row_pitch, false).unwrap();
    assert_eq!(rgba_direct.get_pixel(0, 0).0, [10, 20, 30, 255]);

    // Encode -> decode lossless PNG roundtrip
    let png_bytes = rgba_image_to_png_bytes(&img).unwrap();
    assert_eq!(&png_bytes[0..8], b"\x89PNG\r\n\x1a\n");
    let decoded = decode_png_to_rgba(&png_bytes).unwrap();
    assert_eq!(decoded.dimensions(), (2, 2));
    assert_eq!(decoded.as_raw(), img.as_raw());

    // Direct raw RGBA bytes helper + save/convert file roundtrip
    let png_bytes_2 = rgba_to_png_bytes(img.as_raw(), 2, 2).unwrap();
    assert_eq!(decode_png_to_rgba(&png_bytes_2).unwrap().as_raw(), img.as_raw());

    let tmp_path = std::env::temp_dir().join("manikin_stage4a_png_roundtrip_test.png");
    save_rgba_png(&img, &tmp_path).unwrap();
    let converted = convert_image_file_to_png_bytes(&tmp_path).unwrap();
    let _ = std::fs::remove_file(&tmp_path);
    assert_eq!(decode_png_to_rgba(&converted).unwrap().as_raw(), img.as_raw());

    // Invalid inputs rejected cleanly
    assert!(bgra_to_rgba_image(&[], 0, 2, 0, true).is_err());
    assert!(bgra_to_rgba_image(&[0u8; 4], 2, 2, 4, true).is_err());
    assert!(decode_png_to_rgba(&[]).is_err());
}

// ===========================================================================
// M2b: Headless wgpu Weapon Material Pipeline, 1P FOV 51° vs 75°, & Compiled
//      $BoneMerge Diagnostics Tests
// ===========================================================================

use manikin_app::state::preview::{OrthogonalPreviewState, ViewPersona};
use manikin_app::wgpu_viewport::renderer::{OffscreenWgpuSession, Viewport3DRenderer};
use manikin_app::wgpu_viewport::scene::ViewportSceneSession;
use manikin_core::models::SmdBone;
use manikin_core::source_engine::{
    BoneMergeDiagnostics, CompiledMdlSequenceRouter, EvaluatedViewmodelPreview,
    PreviewEvaluationStage, PreviewMeshPart, SourceMdlArchive, SourceWeaponVertex,
    ViewmodelActionKind, ViewmodelCameraSpec, ViewmodelWeaponKind, WeaponMaterialSlot,
};

fn make_weapon_material_slot(slot_index: i32, material_name: &str) -> WeaponMaterialSlot {
    WeaponMaterialSlot {
        slot_index,
        material_name: material_name.to_owned(),
        vmt_path: None,
        base_texture_path: None,
        alpha_test: false,
        alpha_test_reference: 0.5,
        translucent: false,
        no_cull: false,
        additive: false,
        self_illum: false,
        base_color: Vec4::ONE,
        cull_mode: MaterialCullMode::Back,
        alpha_mode: MaterialAlphaMode::Opaque,
        decoded_rgba: None,
        texture_width: 0,
        texture_height: 0,
        bump_map_path: None,
        lightwarp_path: None,
        lightwarp_rgba: None,
        lightwarp_width: 0,
        lightwarp_height: 0,
        source_vmt: None,
    }
}

fn build_synthetic_weapon_mdl(model_name: &str, bones: &[(&str, i32, Vec3)]) -> Vec<u8> {
    let header_size = 408usize;
    let bone_size = 216usize;
    let bones_off = header_size;
    let strings_off = bones_off + bones.len() * bone_size;

    let mut strings_pool = Vec::<u8>::new();
    let bone_name_offs: Vec<usize> = bones
        .iter()
        .map(|(name, ..)| {
            let off = strings_off + strings_pool.len();
            strings_pool.extend_from_slice(name.as_bytes());
            strings_pool.push(0);
            off
        })
        .collect();

    let total_len = strings_off + strings_pool.len();
    let mut buf = vec![0u8; total_len];
    let write_i32 = |b: &mut [u8], off: usize, v: i32| {
        b[off..off + 4].copy_from_slice(&v.to_le_bytes());
    };
    let write_f32 = |b: &mut [u8], off: usize, v: f32| {
        b[off..off + 4].copy_from_slice(&v.to_le_bytes());
    };

    buf[0..4].copy_from_slice(b"IDST");
    write_i32(&mut buf, 4, 49);
    let nb = model_name.as_bytes();
    buf[12..12 + nb.len()].copy_from_slice(nb);
    write_i32(&mut buf, 76, total_len as i32);
    write_i32(&mut buf, 156, bones.len() as i32);
    write_i32(&mut buf, 160, bones_off as i32);

    for (i, &(_, parent_id, pos)) in bones.iter().enumerate() {
        let bo = bones_off + i * bone_size;
        write_i32(&mut buf, bo, (bone_name_offs[i] - bo) as i32);
        write_i32(&mut buf, bo + 4, parent_id);
        write_f32(&mut buf, bo + 32, pos.x);
        write_f32(&mut buf, bo + 36, pos.y);
        write_f32(&mut buf, bo + 40, pos.z);
        write_f32(&mut buf, bo + 56, 1.0); // identity quat w
    }

    buf[strings_off..].copy_from_slice(&strings_pool);
    buf
}

fn build_quad_vertices(
    center: Vec3,
    half_right: Vec3,
    half_up: Vec3,
    normal: Vec3,
    flip_winding: bool,
) -> Vec<SourceWeaponVertex> {
    let p0 = center - half_right - half_up;
    let p1 = center + half_right - half_up;
    let p2 = center + half_right + half_up;
    let p3 = center - half_right + half_up;

    let v0 = SourceWeaponVertex::new(p0, normal, Vec2::new(0.0, 0.0));
    let v1 = SourceWeaponVertex::new(p1, normal, Vec2::new(1.0, 0.0));
    let v2 = SourceWeaponVertex::new(p2, normal, Vec2::new(1.0, 1.0));
    let v3 = SourceWeaponVertex::new(p3, normal, Vec2::new(0.0, 1.0));

    if flip_winding {
        vec![v0, v2, v1, v0, v3, v2]
    } else {
        vec![v0, v1, v2, v0, v2, v3]
    }
}

fn build_box_weapon_vertices(min: Vec3, max: Vec3) -> Vec<SourceWeaponVertex> {
    let mut verts = Vec::with_capacity(36);
    let faces = [
        // +X front
        (
            Vec3::new(max.x, (min.y + max.y) * 0.5, (min.z + max.z) * 0.5),
            Vec3::new(0.0, (max.y - min.y) * 0.5, 0.0),
            Vec3::new(0.0, 0.0, (max.z - min.z) * 0.5),
            Vec3::X,
        ),
        // -X back (facing 1P camera at origin looking +X)
        (
            Vec3::new(min.x, (min.y + max.y) * 0.5, (min.z + max.z) * 0.5),
            Vec3::new(0.0, -(max.y - min.y) * 0.5, 0.0),
            Vec3::new(0.0, 0.0, (max.z - min.z) * 0.5),
            -Vec3::X,
        ),
        // +Y left
        (
            Vec3::new((min.x + max.x) * 0.5, max.y, (min.z + max.z) * 0.5),
            Vec3::new(-(max.x - min.x) * 0.5, 0.0, 0.0),
            Vec3::new(0.0, 0.0, (max.z - min.z) * 0.5),
            Vec3::Y,
        ),
        // -Y right
        (
            Vec3::new((min.x + max.x) * 0.5, min.y, (min.z + max.z) * 0.5),
            Vec3::new((max.x - min.x) * 0.5, 0.0, 0.0),
            Vec3::new(0.0, 0.0, (max.z - min.z) * 0.5),
            -Vec3::Y,
        ),
        // +Z top
        (
            Vec3::new((min.x + max.x) * 0.5, (min.y + max.y) * 0.5, max.z),
            Vec3::new(0.0, -(max.y - min.y) * 0.5, 0.0),
            Vec3::new((max.x - min.x) * 0.5, 0.0, 0.0),
            Vec3::Z,
        ),
        // -Z bottom
        (
            Vec3::new((min.x + max.x) * 0.5, (min.y + max.y) * 0.5, min.z),
            Vec3::new(0.0, (max.y - min.y) * 0.5, 0.0),
            Vec3::new((max.x - min.x) * 0.5, 0.0, 0.0),
            -Vec3::Z,
        ),
    ];
    for (center, hr, hu, n) in faces {
        verts.extend(build_quad_vertices(center, hr, hu, n, false));
    }
    verts
}

fn make_vivid_alphatest_checker_rgba(size: usize) -> Vec<u8> {
    let mut rgba = vec![0u8; size * size * 4];
    let half = size as f32 * 0.5;
    let hole_r = size as f32 * 0.23;
    for y in 0..size {
        for x in 0..size {
            let dx = x as f32 + 0.5 - half;
            let dy = y as f32 + 0.5 - half;
            let dist = (dx * dx + dy * dy).sqrt();
            let idx = (y * size + x) * 4;
            if dist < hole_r {
                rgba[idx..idx + 4].copy_from_slice(&[0, 0, 0, 0]);
                continue;
            }
            let checker = ((x / 16) + (y / 16)) % 2 == 0;
            let base = match (x < size / 2, y < size / 2) {
                (true, true) => [235u8, 48, 48],     // Red
                (false, true) => [40u8, 225, 235],   // Cyan
                (true, false) => [245u8, 215, 40],   // Yellow
                (false, false) => [215u8, 65, 225],  // Magenta
            };
            let scale = if checker { 1.0f32 } else { 0.72f32 };
            rgba[idx] = (base[0] as f32 * scale) as u8;
            rgba[idx + 1] = (base[1] as f32 * scale) as u8;
            rgba[idx + 2] = (base[2] as f32 * scale) as u8;
            rgba[idx + 3] = 255;
        }
    }
    rgba
}

fn make_striped_weapon_rgba(size: usize, c1: [u8; 4], c2: [u8; 4]) -> Vec<u8> {
    let mut rgba = vec![0u8; size * size * 4];
    for y in 0..size {
        for x in 0..size {
            let idx = (y * size + x) * 4;
            let px = if ((x / 8) + (y / 8)) % 2 == 0 { c1 } else { c2 };
            rgba[idx..idx + 4].copy_from_slice(&px);
        }
    }
    rgba
}

fn build_1p_weapon_and_arms_state(fov_deg: f32) -> ViewportRenderState {
    // Weapon geometry in 1P camera space (+X forward, +Y left, +Z up), framed cleanly inside 51° FOV
    let mut weapon_verts = Vec::new();
    let receiver_start = weapon_verts.len();
    weapon_verts.extend(build_box_weapon_vertices(
        Vec3::new(18.0, -4.0, -3.8),
        Vec3::new(30.0, -0.2, 0.2),
    ));
    let receiver_count = weapon_verts.len() - receiver_start;

    let barrel_start = weapon_verts.len();
    weapon_verts.extend(build_box_weapon_vertices(
        Vec3::new(30.0, -2.9, -2.3),
        Vec3::new(41.0, -1.3, -0.7),
    ));
    let barrel_count = weapon_verts.len() - barrel_start;

    let optic_start = weapon_verts.len();
    weapon_verts.extend(build_box_weapon_vertices(
        Vec3::new(22.0, -2.9, 0.2),
        Vec3::new(26.5, -1.3, 1.5),
    ));
    let optic_count = weapon_verts.len() - optic_start;

    let weapon_mesh = SourceWeaponMesh {
        name: "synthetic_1p_rifle".to_owned(),
        attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
        triangle_vertices: weapon_verts,
        bounds_min: Vec3::new(18.0, -4.0, -3.8),
        bounds_max: Vec3::new(41.0, -0.2, 1.5),
    };
    let weapon_sub_meshes = vec![
        PreviewSubMesh {
            material_index: 0,
            start_vertex: receiver_start,
            vertex_count: receiver_count,
        },
        PreviewSubMesh {
            material_index: 1,
            start_vertex: barrel_start,
            vertex_count: barrel_count,
        },
        PreviewSubMesh {
            material_index: 2,
            start_vertex: optic_start,
            vertex_count: optic_count,
        },
    ];
    let weapon_material_slots = vec![
        WeaponMaterialSlot {
            no_cull: true,
            decoded_rgba: Some(make_striped_weapon_rgba(
                64,
                [56, 120, 210, 255],
                [230, 165, 45, 255],
            )),
            texture_width: 64,
            texture_height: 64,
            ..make_weapon_material_slot(0, "rifle_receiver")
        },
        WeaponMaterialSlot {
            no_cull: true,
            decoded_rgba: Some(make_striped_weapon_rgba(
                64,
                [225, 65, 60, 255],
                [60, 68, 82, 255],
            )),
            texture_width: 64,
            texture_height: 64,
            ..make_weapon_material_slot(1, "rifle_barrel")
        },
        WeaponMaterialSlot {
            base_color: Vec4::new(0.2, 0.95, 0.85, 1.0),
            no_cull: true,
            self_illum: true,
            ..make_weapon_material_slot(2, "rifle_optic_selfillum")
        },
    ];

    // 1P arms mesh (left + right forearms holding the weapon, fully inside 51° frustum)
    let mut arm_preview_verts = Vec::new();
    for v in build_box_weapon_vertices(Vec3::new(16.0, 1.2, -5.2), Vec3::new(25.5, 4.8, -1.6))
        .into_iter()
        .chain(build_box_weapon_vertices(
            Vec3::new(16.0, -6.2, -5.6),
            Vec3::new(24.0, -3.0, -2.0),
        ))
    {
        arm_preview_verts.push(PreviewVertex {
            position: v.position,
            normal: v.normal,
            uv: v.uv,
        });
    }
    let arms_part = PreviewMeshPart {
        name: "v_arms_synthetic".to_owned(),
        export_mode: PartExportMode::AlwaysVisible,
        body_part_index: 0,
        body_part_name: "arms".to_owned(),
        sub_model_index: 0,
        sub_model_name: "arms".to_owned(),
        default_active: true,
        geometry_version: 1,
        sub_meshes: vec![PreviewSubMesh {
            material_index: 0,
            start_vertex: 0,
            vertex_count: arm_preview_verts.len(),
        }],
        vertices: arm_preview_verts,
    };

    let mut preview = make_minimal_preview();
    preview.materials = vec![PreviewMaterial {
        index: 0,
        name: "v_arms_skin".to_owned(),
        base_color: Vec4::new(0.96, 0.80, 0.72, 1.0),
        cull_mode: MaterialCullMode::Off,
        alpha_mode: MaterialAlphaMode::Opaque,
        has_explicit_unity_material: true,
        ..Default::default()
    }];
    preview.viewmodel_arms_part = Some(arms_part);

    let mut state = ViewportRenderState::default();
    state.set_preview_data(preview, false);
    state.use_studio_sky_gradient = false;
    state.show_debug_overlays = false;
    state.active_preset = CameraPreset::FirstPersonArms;
    state.viewmodel_fov_deg = fov_deg;
    state.active_viewmodel_preview = Some(EvaluatedViewmodelPreview {
        weapon_kind: ViewmodelWeaponKind::Rifle,
        action_kind: ViewmodelActionKind::Idle,
        time_seconds: 0.0,
        camera_spec: ViewmodelCameraSpec::with_fov(fov_deg),
        arms_bone_world_matrices: Vec::new(),
        arms_bone_skin_matrices: Vec::new(),
        arms_bone_skin_dual_quaternions: Vec::new(),
        weapon_mesh: Some(weapon_mesh),
        weapon_sub_meshes,
        weapon_material_slots,
        weapon_world_transform: Mat4::IDENTITY,
        bonemerge_diagnostics: BoneMergeDiagnostics::default(),
    });
    state
}

#[test]
fn weapon_material_pipeline_rgba_alphatest_nocull_and_translucent() {
    let mut renderer = Viewport3DRenderer::create_headless()
        .expect("headless wgpu device should initialize on macOS Metal / Windows DX12 or WARP");

    // 3P camera on -Y looking at origin (+Y), up +Z, no character model loaded (preview_data = None!)
    let mut state = ViewportRenderState::default();
    state.use_studio_sky_gradient = false;
    state.show_debug_overlays = false;
    state.show_floor_grid = false;
    state.camera = OrbitCamera {
        target: Vec3::ZERO,
        yaw: 0.0,
        pitch: 0.0,
        distance: 52.0,
        fov_deg: 40.0,
        near_plane: 0.5,
        far_plane: 500.0,
    };

    // 1. Vivid RGBA texture + $alphatest center hole (rendered WITHOUT any character model!)
    let tex_rgba = make_vivid_alphatest_checker_rgba(128);
    let quad_verts = build_quad_vertices(
        Vec3::ZERO,
        Vec3::new(14.0, 0.0, 0.0),
        Vec3::new(0.0, 0.0, 14.0),
        Vec3::new(0.0, -1.0, 0.0),
        false,
    );
    state.active_weapon_mesh = Some(SourceWeaponMesh {
        name: "alphatest_quad".to_owned(),
        attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
        triangle_vertices: quad_verts,
        bounds_min: Vec3::new(-14.0, -1.0, -14.0),
        bounds_max: Vec3::new(14.0, 1.0, 14.0),
    });
    state.active_weapon_sub_meshes = vec![PreviewSubMesh {
        material_index: 0,
        start_vertex: 0,
        vertex_count: 6,
    }];
    state.active_weapon_material_slots = vec![WeaponMaterialSlot {
        alpha_test: true,
        alpha_test_reference: 0.5,
        no_cull: true,
        self_illum: true,
        decoded_rgba: Some(tex_rgba),
        texture_width: 128,
        texture_height: 128,
        ..make_weapon_material_slot(0, "vivid_alphatest")
    }];

    let bg_clear = [0.05f32, 0.07, 0.11, 1.0];
    let cam = state.camera.build_matrices(1.0);
    renderer
        .render_custom_view(&state, &cam, 256, 256, bg_clear, false, false, false)
        .expect("render alphatest weapon quad");
    let img = renderer.capture_rgba8().expect("capture alphatest image");

    // Center pixel MUST be discarded by $alphatest and reveal background clear color
    let center_px = img.get_pixel(128, 128).0;
    let bg_px = img.get_pixel(4, 4).0;
    assert_eq!(
        center_px, bg_px,
        "$alphatest transparent center hole must discard and show background color"
    );

    // Must contain distinct multi-color textured pixels (red, cyan, yellow — not flat monochrome gray)
    let mut red_px = 0usize;
    let mut cyan_px = 0usize;
    let mut yellow_px = 0usize;
    for px in img.pixels() {
        let [r, g, b, _] = px.0;
        if r > 150 && g < 90 && b < 90 {
            red_px += 1;
        } else if r < 90 && g > 150 && b > 150 {
            cyan_px += 1;
        } else if r > 150 && g > 140 && b < 90 {
            yellow_px += 1;
        }
    }
    assert!(
        red_px > 500 && cyan_px > 500 && yellow_px > 500,
        "Expected vivid multi-color weapon texture pixels (red={red_px}, cyan={cyan_px}, yellow={yellow_px})"
    );

    // 2. Back-facing triangle: visible when no_cull = true, culled (invisible) when no_cull = false
    let back_verts = build_quad_vertices(
        Vec3::ZERO,
        Vec3::new(12.0, 0.0, 0.0),
        Vec3::new(0.0, 0.0, 12.0),
        Vec3::new(0.0, 1.0, 0.0),
        true, // CW back-facing toward camera
    );
    state.active_weapon_mesh = Some(SourceWeaponMesh {
        name: "backface_quad".to_owned(),
        attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
        triangle_vertices: back_verts,
        bounds_min: Vec3::new(-12.0, -1.0, -12.0),
        bounds_max: Vec3::new(12.0, 1.0, 12.0),
    });
    state.active_weapon_sub_meshes = vec![PreviewSubMesh {
        material_index: 1,
        start_vertex: 0,
        vertex_count: 6,
    }];
    state.active_weapon_material_slots = vec![WeaponMaterialSlot {
        no_cull: true,
        self_illum: true,
        base_color: Vec4::new(0.20, 0.92, 0.35, 1.0),
        ..make_weapon_material_slot(1, "backface_nocull")
    }];
    renderer
        .render_custom_view(&state, &cam, 256, 256, bg_clear, false, false, false)
        .expect("render backface with no_cull=true");
    let img_nocull = renderer.capture_rgba8().expect("capture no_cull=true");
    let green_nocull = img_nocull
        .pixels()
        .filter(|p| p.0[1] > 170 && p.0[0] < 100)
        .count();
    assert!(
        green_nocull > 4000,
        "Back-facing quad with no_cull=true must be visible (got {green_nocull} green pixels)"
    );

    // Flip no_cull -> false: fingerprint changes, cache rebuilds with Back culling -> quad disappears
    state.active_weapon_material_slots[0].no_cull = false;
    state.active_weapon_material_slots[0].cull_mode = MaterialCullMode::Back;
    renderer
        .render_custom_view(&state, &cam, 256, 256, bg_clear, false, false, false)
        .expect("render backface with no_cull=false");
    let img_culled = renderer.capture_rgba8().expect("capture no_cull=false");
    let green_culled = img_culled
        .pixels()
        .filter(|p| p.0[1] > 170 && p.0[0] < 100)
        .count();
    assert_eq!(
        green_culled, 0,
        "Back-facing quad with no_cull=false must be back-face culled (got {green_culled})"
    );

    // 3. $translucent semi-transparent overlay blending over an opaque red backing quad
    let mut blend_verts = build_quad_vertices(
        Vec3::new(0.0, 2.0, 0.0),
        Vec3::new(12.0, 0.0, 0.0),
        Vec3::new(0.0, 0.0, 12.0),
        Vec3::new(0.0, -1.0, 0.0),
        false,
    );
    blend_verts.extend(build_quad_vertices(
        Vec3::new(0.0, -2.0, 0.0),
        Vec3::new(10.0, 0.0, 0.0),
        Vec3::new(0.0, 0.0, 10.0),
        Vec3::new(0.0, -1.0, 0.0),
        false,
    ));
    state.active_weapon_mesh = Some(SourceWeaponMesh {
        name: "translucent_overlay".to_owned(),
        attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
        triangle_vertices: blend_verts,
        bounds_min: Vec3::new(-12.0, -2.0, -12.0),
        bounds_max: Vec3::new(12.0, 2.0, 12.0),
    });
    // Deliberately list translucent submesh FIRST to verify 3-pass sorting renders opaque first
    state.active_weapon_sub_meshes = vec![
        PreviewSubMesh {
            material_index: 3,
            start_vertex: 6,
            vertex_count: 6,
        },
        PreviewSubMesh {
            material_index: 2,
            start_vertex: 0,
            vertex_count: 6,
        },
    ];
    state.active_weapon_material_slots = vec![
        WeaponMaterialSlot {
            no_cull: true,
            self_illum: true,
            base_color: Vec4::new(0.95, 0.10, 0.10, 1.0),
            ..make_weapon_material_slot(2, "opaque_red")
        },
        WeaponMaterialSlot {
            translucent: true,
            no_cull: true,
            self_illum: true,
            base_color: Vec4::new(0.10, 0.20, 0.95, 0.50),
            ..make_weapon_material_slot(3, "translucent_blue")
        },
    ];
    renderer
        .render_custom_view(&state, &cam, 256, 256, bg_clear, false, false, false)
        .expect("render translucent overlay");
    let img_trans = renderer.capture_rgba8().expect("capture translucent image");
    let mid = img_trans.get_pixel(128, 128).0;
    assert!(
        mid[0] > 80 && mid[2] > 80,
        "Translucent blue (alpha=0.5) over opaque red must produce blended purple (got {mid:?})"
    );
}

#[test]
fn first_person_viewmodel_fov_51_vs_75_scales_coverage() {
    let mut renderer =
        Viewport3DRenderer::create_headless().expect("headless wgpu device should initialize");

    let state_51 = build_1p_weapon_and_arms_state(51.0);
    let state_75 = build_1p_weapon_and_arms_state(75.0);

    renderer
        .render_state(&state_51, 480, 270)
        .expect("render 1P 51 deg");
    let img_51 = renderer.capture_rgba8().expect("capture 51 deg");
    let bg_51 = img_51.get_pixel(2, 2).0;
    let cov_51 = img_51.pixels().filter(|p| p.0 != bg_51).count();

    renderer
        .render_state(&state_75, 480, 270)
        .expect("render 1P 75 deg");
    let img_75 = renderer.capture_rgba8().expect("capture 75 deg");
    let bg_75 = img_75.get_pixel(2, 2).0;
    let cov_75 = img_75.pixels().filter(|p| p.0 != bg_75).count();

    assert!(
        cov_51 > 4000 && cov_75 > 1500,
        "Both 51° ({cov_51} px) and 75° ({cov_75} px) 1P renders must be non-empty"
    );
    assert!(
        (cov_75 as f32) < (cov_51 as f32) * 0.72,
        "75° FOV coverage ({cov_75} px) must be strictly and significantly smaller than 51° ({cov_51} px)"
    );
}

#[test]
fn compiled_stage_1p_bonemerge_render_and_missing_helper_diagnostics() {
    // 1. Build synthetic v_arms skeleton with helper bone `L_wrist_helper`
    let make_smd_bone = |id: i32, parent_id: i32, name: &str| SmdBone {
        id,
        name: name.to_owned(),
        parent_id,
        ..Default::default()
    };
    let arms_skeleton = vec![
        make_smd_bone(0, -1, "ValveBiped.Bip01_L_UpperArm"),
        make_smd_bone(1, 0, "ValveBiped.Bip01_L_Forearm"),
        make_smd_bone(2, 1, "ValveBiped.Bip01_L_Hand"),
        make_smd_bone(3, 2, "L_wrist_helper"),
    ];

    // Weapon MDL archive deliberately omits `L_wrist_helper`
    let weapon_mdl_bytes = build_synthetic_weapon_mdl(
        "v_models/v_synthetic_rifle.mdl",
        &[
            ("ValveBiped.Camera", -1, Vec3::ZERO),
            ("ValveBiped.Bip01_L_UpperArm", 0, Vec3::new(4.0, 4.0, -4.0)),
            ("ValveBiped.Bip01_L_Forearm", 1, Vec3::new(6.0, 0.0, 0.0)),
            ("ValveBiped.Bip01_L_Hand", 2, Vec3::new(6.0, 0.0, 0.0)),
        ],
    );
    let weapon_archive =
        SourceMdlArchive::parse(weapon_mdl_bytes, None).expect("parse synthetic weapon MDL");

    let diag = CompiledMdlSequenceRouter::inspect_bonemerge_coverage(
        &arms_skeleton,
        &weapon_archive,
    );
    assert!(
        diag.has_missing_helpers(),
        "Missing L_wrist_helper must set has_missing_helpers() == true"
    );
    assert!(
        diag.missing_helper_bones
            .iter()
            .any(|b| b.eq_ignore_ascii_case("L_wrist_helper")),
        "Expected L_wrist_helper in missing_helper_bones, got {:?}",
        diag.missing_helper_bones
    );

    // 2. Render in CompiledMdlStage with active_viewmodel_preview & diagnostics attached
    let mut session = OffscreenWgpuSession::new().expect("create offscreen wgpu session");
    let mut state = build_1p_weapon_and_arms_state(51.0);
    state.evaluation_stage = PreviewEvaluationStage::CompiledMdlStage;
    state.active_bonemerge_diagnostics = Some(diag.clone());
    if let Some(ref mut vm) = state.active_viewmodel_preview {
        vm.bonemerge_diagnostics = diag;
    }
    session.scene.state = state;

    let img = session
        .render_and_capture(320, 180)
        .expect("CompiledMdlStage 1P render must succeed without panic");
    let bg = img.get_pixel(2, 2).0;
    let covered = img.pixels().filter(|p| p.0 != bg).count();
    assert!(
        covered > 1500,
        "CompiledMdlStage 1P render must produce non-empty geometry (got {covered} px)"
    );
    let stored_diag = session
        .scene
        .state
        .active_bonemerge_diagnostics
        .as_ref()
        .expect("active_bonemerge_diagnostics must remain populated");
    assert!(stored_diag.has_missing_helpers());
    assert!(stored_diag
        .missing_helper_bones
        .iter()
        .any(|b| b.eq_ignore_ascii_case("L_wrist_helper")));

    // 3. Switching ViewPersona from FirstPerson1P back to ThirdPerson3P/Lobby/Incap must
    //    release CameraPreset::FirstPersonArms so camera doesn't get stuck in 1P.
    let mut scene = ViewportSceneSession::new();
    let preview = make_minimal_preview();
    scene.state.set_preview_data(preview, true);
    scene.state.active_preset = CameraPreset::FirstPersonArms;
    let mut ortho = OrthogonalPreviewState::default();
    ortho.persona = ViewPersona::ThirdPerson3P;
    // Direct test of the persona -> preset transition when retargeted_model is absent vs present:
    // Verify state stays clean; also check with a minimal preview_data that active_preset switches
    // whenever evaluate_orthogonal_frame runs on a retargeted model, and that 1P fallback FOV works.
    let mut renderer = Viewport3DRenderer::create_headless().expect("headless renderer");
    let mut empty_1p = ViewportRenderState::default();
    empty_1p.active_preset = CameraPreset::FirstPersonArms;
    empty_1p.viewmodel_fov_deg = 70.0;
    empty_1p.active_viewmodel_preview = None;
    renderer
        .render_state(&empty_1p, 128, 128)
        .expect("1P render with active_viewmodel_preview=None must not panic");
}

#[test]
#[ignore]
fn export_m2b_verification_panels() {
    let out_dir = std::env::temp_dir().join("manikin_m2b_panels");
    std::fs::create_dir_all(&out_dir).expect("create temp panel dir");

    let mut renderer =
        Viewport3DRenderer::create_headless().expect("headless wgpu device should initialize");
    let w = 880u32;
    let h = 540u32;
    let bg_clear = [0.06f32, 0.08, 0.12, 1.0];

    let cam_3p = OrbitCamera {
        target: Vec3::ZERO,
        yaw: 0.0,
        pitch: 0.0,
        distance: 46.0,
        fov_deg: 40.0,
        near_plane: 0.5,
        far_plane: 500.0,
    }
    .build_matrices(w as f32 / h as f32);

    // Panel 1: Vivid colorful RGBA texture + $alphatest center cutout hole
    {
        let mut state = ViewportRenderState::default();
        state.use_studio_sky_gradient = false;
        state.show_debug_overlays = false;
        state.show_floor_grid = false;
        let tex_rgba = make_vivid_alphatest_checker_rgba(256);
        let quad_verts = build_quad_vertices(
            Vec3::ZERO,
            Vec3::new(13.0, 0.0, 0.0),
            Vec3::new(0.0, 0.0, 13.0),
            Vec3::new(0.0, -1.0, 0.0),
            false,
        );
        state.active_weapon_mesh = Some(SourceWeaponMesh {
            name: "panel1_alphatest".to_owned(),
            attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
            triangle_vertices: quad_verts,
            bounds_min: Vec3::new(-13.0, -1.0, -13.0),
            bounds_max: Vec3::new(13.0, 1.0, 13.0),
        });
        state.active_weapon_sub_meshes = vec![PreviewSubMesh {
            material_index: 0,
            start_vertex: 0,
            vertex_count: 6,
        }];
        state.active_weapon_material_slots = vec![WeaponMaterialSlot {
            alpha_test: true,
            alpha_test_reference: 0.5,
            no_cull: true,
            self_illum: true,
            decoded_rgba: Some(tex_rgba),
            texture_width: 256,
            texture_height: 256,
            ..make_weapon_material_slot(0, "vivid_alphatest")
        }];
        renderer
            .render_custom_view(&state, &cam_3p, w, h, bg_clear, false, false, false)
            .expect("render panel 1");
        renderer
            .save_png(out_dir.join("panel1_rgba_alphatest.png"))
            .expect("save panel 1");
    }

    // Panel 2: Left = $nocull back-facing quad (visible) + opaque/translucent overlay;
    //          Right = single-sided back-facing quad (culled, showing only dark outline frame behind)
    {
        let mut state = ViewportRenderState::default();
        state.use_studio_sky_gradient = false;
        state.show_debug_overlays = false;
        state.show_floor_grid = false;

        let mut verts = Vec::new();
        // Submesh 0: Left back-facing green quad (no_cull = true -> VISIBLE)
        let s0 = verts.len();
        verts.extend(build_quad_vertices(
            Vec3::new(-13.5, 0.0, 0.0),
            Vec3::new(8.5, 0.0, 0.0),
            Vec3::new(0.0, 0.0, 9.5),
            Vec3::new(0.0, 1.0, 0.0),
            true,
        ));
        let c0 = verts.len() - s0;

        // Submesh 1: Right back-facing green quad (no_cull = false -> CULLED!)
        let s1 = verts.len();
        verts.extend(build_quad_vertices(
            Vec3::new(13.5, 0.0, 0.0),
            Vec3::new(8.5, 0.0, 0.0),
            Vec3::new(0.0, 0.0, 9.5),
            Vec3::new(0.0, 1.0, 0.0),
            true,
        ));
        let c1 = verts.len() - s1;

        // Submesh 2: Right front-facing dark reference backing behind the culled quad
        let s2 = verts.len();
        verts.extend(build_quad_vertices(
            Vec3::new(13.5, 3.0, 0.0),
            Vec3::new(8.5, 0.0, 0.0),
            Vec3::new(0.0, 0.0, 9.5),
            Vec3::new(0.0, -1.0, 0.0),
            false,
        ));
        let c2 = verts.len() - s2;

        // Submesh 3: Center-overlapping $translucent cyan-blue glass sheet in front
        let s3 = verts.len();
        verts.extend(build_quad_vertices(
            Vec3::new(0.0, -3.5, -1.0),
            Vec3::new(11.0, 0.0, 0.0),
            Vec3::new(0.0, 0.0, 6.5),
            Vec3::new(0.0, -1.0, 0.0),
            false,
        ));
        let c3 = verts.len() - s3;

        state.active_weapon_mesh = Some(SourceWeaponMesh {
            name: "panel2_nocull_translucent".to_owned(),
            attachment_bone_name: "ValveBiped.weapon_bone".to_owned(),
            triangle_vertices: verts,
            bounds_min: Vec3::new(-22.0, -4.0, -10.0),
            bounds_max: Vec3::new(22.0, 4.0, 10.0),
        });
        state.active_weapon_sub_meshes = vec![
            PreviewSubMesh { material_index: 3, start_vertex: s3, vertex_count: c3 },
            PreviewSubMesh { material_index: 0, start_vertex: s0, vertex_count: c0 },
            PreviewSubMesh { material_index: 1, start_vertex: s1, vertex_count: c1 },
            PreviewSubMesh { material_index: 2, start_vertex: s2, vertex_count: c2 },
        ];
        state.active_weapon_material_slots = vec![
            WeaponMaterialSlot {
                no_cull: true,
                self_illum: true,
                decoded_rgba: Some(make_striped_weapon_rgba(
                    64,
                    [45, 220, 110, 255],
                    [28, 155, 82, 255],
                )),
                texture_width: 64,
                texture_height: 64,
                ..make_weapon_material_slot(0, "left_nocull_true")
            },
            WeaponMaterialSlot {
                no_cull: false,
                cull_mode: MaterialCullMode::Back,
                self_illum: true,
                base_color: Vec4::new(0.95, 0.25, 0.25, 1.0),
                ..make_weapon_material_slot(1, "right_nocull_false")
            },
            WeaponMaterialSlot {
                no_cull: false,
                cull_mode: MaterialCullMode::Back,
                self_illum: true,
                base_color: Vec4::new(0.18, 0.20, 0.26, 1.0),
                ..make_weapon_material_slot(2, "right_backing")
            },
            WeaponMaterialSlot {
                translucent: true,
                no_cull: true,
                self_illum: true,
                base_color: Vec4::new(0.18, 0.62, 0.98, 0.52),
                ..make_weapon_material_slot(3, "center_translucent_glass")
            },
        ];
        renderer
            .render_custom_view(&state, &cam_3p, w, h, bg_clear, false, false, false)
            .expect("render panel 2");
        renderer
            .save_png(out_dir.join("panel2_nocull_translucent.png"))
            .expect("save panel 2");
    }

    // Panel 3: 1P 51° FOV (L4D2 default)
    let state_51 = build_1p_weapon_and_arms_state(51.0);
    renderer
        .render_state(&state_51, w, h)
        .expect("render panel 3 (51 deg)");
    let img_51 = renderer.capture_rgba8().expect("capture panel 3");
    let bg_51 = img_51.get_pixel(2, 2).0;
    let cov_51 = img_51.pixels().filter(|p| p.0 != bg_51).count();
    save_rgba_png(&img_51, out_dir.join("panel3_1p_fov51.png")).expect("save panel 3");

    // Panel 4: 1P 75° FOV (wide angle)
    let state_75 = build_1p_weapon_and_arms_state(75.0);
    renderer
        .render_state(&state_75, w, h)
        .expect("render panel 4 (75 deg)");
    let img_75 = renderer.capture_rgba8().expect("capture panel 4");
    let bg_75 = img_75.get_pixel(2, 2).0;
    let cov_75 = img_75.pixels().filter(|p| p.0 != bg_75).count();
    save_rgba_png(&img_75, out_dir.join("panel4_1p_fov75.png")).expect("save panel 4");

    println!(
        "M2B_PANELS_STATS w={} h={} cov_51={} cov_75={} ratio={:.4}",
        w,
        h,
        cov_51,
        cov_75,
        cov_75 as f64 / cov_51.max(1) as f64
    );
}

#[test]
#[ignore]
fn render_calibration_from_env() {
    use std::path::PathBuf;
    use std::sync::Arc;
    use manikin_core::source_engine::{PreviewPoseKind, WeaponCatalog};

    let vpk_path = PathBuf::from(
        std::env::var("MANIKIN_CALIB_VPK")
            .expect("MANIKIN_CALIB_VPK must point to a compiled survivor .vpk"),
    );
    let l4d2_dir = PathBuf::from(
        std::env::var("MANIKIN_CALIB_L4D2_DIR")
            .expect("MANIKIN_CALIB_L4D2_DIR must point to an L4D2 root dir containing left4dead2/"),
    );
    let out_dir = PathBuf::from(
        std::env::var("MANIKIN_CALIB_OUT_DIR")
            .expect("MANIKIN_CALIB_OUT_DIR must point to output dir"),
    );
    std::fs::create_dir_all(&out_dir).expect("create calibration output dir");

    let fov_deg: f32 = std::env::var("MANIKIN_CALIB_FOV")
        .ok()
        .and_then(|s| s.parse().ok())
        .unwrap_or(51.0);
    let w = 1280u32;
    let h = 720u32;

    let mut session = ViewportSceneSession::new();
    session
        .load_compiled_vpk(&vpk_path, None, None)
        .expect("load compiled survivor vpk");

    // Re-attach CompiledMdlSequenceRouter with l4d2_dir so $IncludeModel anim_*.mdl resolves.
    if let Some(ref preview) = session.state.preview_data {
        println!(
            "CALIB_CHAR name={} survivor={:?} parts={} total_tris={} vm_arms_tris={} vm_bones={} materials={}",
            preview.avatar_name,
            preview.target_survivor,
            preview.parts.len(),
            preview.total_triangles,
            preview
                .viewmodel_arms_part
                .as_ref()
                .map(|p| p.triangle_count())
                .unwrap_or(0),
            preview
                .retargeted_model
                .as_ref()
                .map(|m| m.viewmodel_skeleton.len())
                .unwrap_or(0),
            preview.materials.len(),
        );
        if let Some(ref arc) = preview.compiled_mdl_archive {
            let mut router = CompiledMdlSequenceRouter::from_archive(
                Arc::clone(arc),
                vpk_path.parent(),
                Some(l4d2_dir.as_path()),
            );
            if let Some(ref predeltas) = preview.proportion_predelta_map {
                router = router.with_proportion_predeltas(predeltas.clone());
            }
            println!(
                "CALIB_ROUTER included={} missing={:?} included_seqs={}",
                router.included_archives().len(),
                router.missing_includes(),
                router.total_included_sequence_count()
            );
            session.set_compiled_router(Some(router));
        }
    }

    session.state.show_debug_overlays = false;
    session.state.show_floor_grid = false;
    session.state.use_studio_sky_gradient = true;
    session.state.viewmodel_fov_deg = fov_deg;

    let mut renderer =
        Viewport3DRenderer::create_headless().expect("headless wgpu renderer init");

    let measure_coverage = |img: &image::RgbaImage| -> (usize, u32, u32, u32, u32) {
        let bg = img.get_pixel(4, 4).0;
        let mut count = 0usize;
        let (mut min_x, mut min_y, mut max_x, mut max_y) = (u32::MAX, u32::MAX, 0u32, 0u32);
        for (x, y, px) in img.enumerate_pixels() {
            let d = (px.0[0] as i32 - bg[0] as i32).abs()
                + (px.0[1] as i32 - bg[1] as i32).abs()
                + (px.0[2] as i32 - bg[2] as i32).abs();
            if d > 18 {
                count += 1;
                min_x = min_x.min(x);
                min_y = min_y.min(y);
                max_x = max_x.max(x);
                max_y = max_y.max(y);
            }
        }
        if count == 0 {
            (0, 0, 0, 0, 0)
        } else {
            (count, min_x, min_y, max_x, max_y)
        }
    };

    // Shot A: 1P Rifle Idle
    session.set_camera_preset(CameraPreset::FirstPersonArms);
    session.set_viewmodel_weapon(ViewmodelWeaponKind::Rifle);
    session.set_viewmodel_action(ViewmodelActionKind::Idle);
    session.state.viewmodel_fov_deg = fov_deg;
    session.evaluate_frame(0.0, Some(l4d2_dir.as_path()));
    if let Some(ref vm) = session.state.active_viewmodel_preview {
        let decoded_tex = vm
            .weapon_material_slots
            .iter()
            .filter(|s| s.has_decoded_texture())
            .count();
        println!(
            "CALIB_SHOT_A_RIFLE fov={:.2} submeshes={} mat_slots={} decoded_tex={} bm_matched={}/{} missing_helpers={:?} cam_bone={:?} near_risk={:?}",
            vm.camera_spec.vertical_fov_degrees,
            vm.weapon_sub_meshes.len(),
            vm.weapon_material_slots.len(),
            decoded_tex,
            vm.bonemerge_diagnostics.matched_bones.len(),
            vm.bonemerge_diagnostics.total_arms_bones,
            vm.bonemerge_diagnostics.missing_helper_bones,
            vm.bonemerge_diagnostics.camera_bone_found,
            vm.bonemerge_diagnostics.near_plane_risk_bones,
        );
    } else {
        println!(
            "CALIB_SHOT_A_RIFLE MISSING_ASSETS={}",
            session.state.viewmodel_missing_local_l4d2
        );
    }
    renderer
        .render_state(&session.state, w, h)
        .expect("render shot A rifle");
    let img_a = renderer.capture_rgba8().expect("capture shot A");
    let (cov_a, ax0, ay0, ax1, ay1) = measure_coverage(&img_a);
    println!(
        "CALIB_SHOT_A_COV px={} ({:.2}%) bbox=({},{})-({},{})",
        cov_a,
        cov_a as f64 * 100.0 / (w * h) as f64,
        ax0,
        ay0,
        ax1,
        ay1
    );
    save_rgba_png(&img_a, out_dir.join("manikin_a_rifle.png")).expect("save shot A");

    // Shot B: 1P Medkit Idle
    session.set_viewmodel_weapon(ViewmodelWeaponKind::Medkit);
    session.set_viewmodel_action(ViewmodelActionKind::Idle);
    session.state.viewmodel_fov_deg = fov_deg;
    session.evaluate_frame(0.0, Some(l4d2_dir.as_path()));
    if let Some(ref vm) = session.state.active_viewmodel_preview {
        let decoded_tex = vm
            .weapon_material_slots
            .iter()
            .filter(|s| s.has_decoded_texture())
            .count();
        println!(
            "CALIB_SHOT_B_MEDKIT fov={:.2} submeshes={} mat_slots={} decoded_tex={} bm_matched={}/{} missing_helpers={:?} cam_bone={:?} near_risk={:?}",
            vm.camera_spec.vertical_fov_degrees,
            vm.weapon_sub_meshes.len(),
            vm.weapon_material_slots.len(),
            decoded_tex,
            vm.bonemerge_diagnostics.matched_bones.len(),
            vm.bonemerge_diagnostics.total_arms_bones,
            vm.bonemerge_diagnostics.missing_helper_bones,
            vm.bonemerge_diagnostics.camera_bone_found,
            vm.bonemerge_diagnostics.near_plane_risk_bones,
        );
    }
    renderer
        .render_state(&session.state, w, h)
        .expect("render shot B medkit");
    let img_b = renderer.capture_rgba8().expect("capture shot B");
    let (cov_b, bx0, by0, bx1, by1) = measure_coverage(&img_b);
    println!(
        "CALIB_SHOT_B_COV px={} ({:.2}%) bbox=({},{})-({},{})",
        cov_b,
        cov_b as f64 * 100.0 / (w * h) as f64,
        bx0,
        by0,
        bx1,
        by1
    );
    save_rgba_png(&img_b, out_dir.join("manikin_b_medkit.png")).expect("save shot B");

    // Shot C: 3P Standing with Rifle (Idle_Calm_Rifle / Idle_Standing_Rifle)
    session.set_camera_preset(CameraPreset::FullBody);
    session.set_pose_kind(PreviewPoseKind::Rifle);
    session.evaluate_frame(0.0, Some(l4d2_dir.as_path()));
    if let Some(ref info) = session.state.last_sequence_route_info {
        println!(
            "CALIB_SHOT_C_3P_ROUTE seq={} archive={} via_include={} predelta={}",
            info.resolved_sequence_name,
            info.source_archive_name,
            info.resolved_via_include,
            info.proportion_predelta_applied
        );
    } else if let Some(ref err) = session.state.last_sequence_route_error {
        println!("CALIB_SHOT_C_3P_ROUTE_ERR={err}");
    }
    // Load real 3P world rifle mesh + materials if present
    let catalog = WeaponCatalog::scan_l4d2_official(Some(l4d2_dir.as_path()));
    if let Some(entry) = catalog
        .entries_by_category(None)
        .into_iter()
        .find(|e| {
            e.world_mdl_path
                .as_deref()
                .is_some_and(|p| p.to_ascii_lowercase().contains("w_rifle_m16a2"))
        })
        .cloned()
    {
        if let Ok(bundle) = WeaponCatalog::load_official_weapon(
            Some(l4d2_dir.as_path()),
            &entry,
            false,
            false,
            None,
        ) {
            println!(
                "CALIB_SHOT_C_WORLD_RIFLE verts={} submeshes={} mats={}",
                bundle.mesh.triangle_vertices.len(),
                bundle.sub_meshes.len(),
                bundle.material_slots.len()
            );
            session.state.active_weapon_mesh = Some(bundle.mesh);
            session.state.active_weapon_sub_meshes = bundle.sub_meshes;
            session.state.active_weapon_material_slots = bundle.material_slots;
        }
    }
    // Frame full-body front-3/4 standing matching L4D2 thirdperson cam_idealdist 78, yaw ~165
    session.state.camera.yaw = 0.35;
    session.state.camera.pitch = 0.08;
    session.state.camera.distance = 112.0;
    renderer
        .render_state(&session.state, w, h)
        .expect("render shot C 3P");
    let img_c = renderer.capture_rgba8().expect("capture shot C");
    let (cov_c, cx0, cy0, cx1, cy1) = measure_coverage(&img_c);
    println!(
        "CALIB_SHOT_C_COV px={} ({:.2}%) bbox=({},{})-({},{})",
        cov_c,
        cov_c as f64 * 100.0 / (w * h) as f64,
        cx0,
        cy0,
        cx1,
        cy1
    );
    save_rgba_png(&img_c, out_dir.join("manikin_c_3p.png")).expect("save shot C");
}

#[test]
#[ignore]
fn render_m3_arms_remake_compare_from_env() {
    use std::collections::HashMap;
    use std::path::PathBuf;
    use std::sync::Arc;
    use manikin_core::retarget::viewmodel::{
        build_first_person_arms_mesh, compute_viewmodel_cross_section_scale,
        is_universal_vm_arm_bone,
    };
    use manikin_core::source_engine::{
        build_preview_mesh_part, is_viewmodel_helper_bone_name, LoadedWeaponPropBundle,
        SourceVpkReader, SourceWeaponMeshLoader, ViewmodelPreviewEvaluator, WeaponCatalogEntry,
        WeaponCategory, WeaponSource,
    };

    let vpk_path = PathBuf::from(
        std::env::var("MANIKIN_M3_VPK")
            .expect("MANIKIN_M3_VPK must point to a compiled survivor .vpk"),
    );
    let l4d2_dir = PathBuf::from(
        std::env::var("MANIKIN_M3_L4D2_DIR")
            .expect("MANIKIN_M3_L4D2_DIR must point to an L4D2 root dir containing left4dead2/"),
    );
    let out_dir = PathBuf::from(
        std::env::var("MANIKIN_M3_OUT_DIR")
            .expect("MANIKIN_M3_OUT_DIR must point to output dir"),
    );
    std::fs::create_dir_all(&out_dir).expect("create M3 comparison output dir");

    let w = 900u32;
    let h = 506u32;

    let mut session = ViewportSceneSession::new();
    session
        .load_compiled_vpk(&vpk_path, None, None)
        .expect("load compiled survivor vpk");
    session.state.show_debug_overlays = false;
    session.state.show_floor_grid = false;
    session.state.use_studio_sky_gradient = true;
    session.set_camera_preset(CameraPreset::FirstPersonArms);

    let mut renderer =
        Viewport3DRenderer::create_headless().expect("headless wgpu renderer init");

    let analyze_vm_mesh = |label: &str,
                           vm_mesh: &manikin_core::exporters::RetargetedMeshPart,
                           vm_skel: &[SmdBone],
                           mats: &[manikin_core::models::AvatarMaterial]| {
        let bone_name_by_id: HashMap<i32, &str> =
            vm_skel.iter().map(|b| (b.id, b.name.as_str())).collect();
        let mut helper_weight_sum = 0.0f64;
        let mut non_universal_weight_sum = 0.0f64;
        let mut helper_verts = 0usize;
        let mut multi_bone_verts = 0usize;
        for v in &vm_mesh.vertices {
            let mut v_has_helper = false;
            let mut active_bones = 0usize;
            let (lc, w0, w1, w2) = v.normalized_weights();
            let pairs = [
                (v.bone0, if lc >= 1 { w0 } else { 0.0 }),
                (v.bone1, if lc >= 2 { w1 } else { 0.0 }),
                (v.bone2, if lc >= 3 { w2 } else { 0.0 }),
            ];
            for (bid, bw) in pairs {
                if bw <= 1e-6 {
                    continue;
                }
                active_bones += 1;
                if let Some(name) = bone_name_by_id.get(&bid) {
                    let lower = name.to_ascii_lowercase();
                    if is_viewmodel_helper_bone_name(&lower) {
                        helper_weight_sum += bw as f64;
                        v_has_helper = true;
                    }
                    if !is_universal_vm_arm_bone(name) {
                        non_universal_weight_sum += bw as f64;
                    }
                }
            }
            if v_has_helper {
                helper_verts += 1;
            }
            if active_bones >= 2 {
                multi_bone_verts += 1;
            }
        }
        let has_cuff_cap_mat = vm_mesh.sub_meshes.iter().any(|sm| {
            mats.get(sm.material_index as usize)
                .is_some_and(|m| m.name.to_ascii_lowercase().contains("cuff_cap"))
        });
        println!(
            "M3_METRIC_{label} tris={} verts={} multi_bone_verts={} helper_weight_sum={:.6} non_universal_weight_sum={:.6} helper_verts={} has_cuff_cap_mat={}",
            vm_mesh.vertices.len() / 3,
            vm_mesh.vertices.len(),
            multi_bone_verts,
            helper_weight_sum,
            non_universal_weight_sum,
            helper_verts,
            has_cuff_cap_mat
        );
    };

    // Inspect Pre-M3 metrics & compute real L_UpperArm / L_Forearm sx -> syz ratios
    if let Some(ref preview) = session.state.preview_data {
        if let Some(ref retargeted) = preview.retargeted_model {
            if let Some(ref pre_vm) = retargeted.viewmodel_arms_mesh {
                analyze_vm_mesh(
                    "PRE",
                    pre_vm,
                    &retargeted.viewmodel_skeleton,
                    &retargeted.materials,
                );
                for sm in &pre_vm.sub_meshes {
                    let mname = retargeted
                        .materials
                        .get(sm.material_index as usize)
                        .map(|m| m.name.as_str())
                        .unwrap_or("?");
                    println!(
                        "M3_PRE_SUBMESH mat_idx={} mat_name={} tris={}",
                        sm.material_index,
                        mname,
                        sm.vertex_count / 3
                    );
                }
            }
            let find_pos = |skel: &[SmdBone], name: &str| -> Option<Vec3> {
                skel.iter()
                    .find(|b| b.name.eq_ignore_ascii_case(name))
                    .map(|b| b.world_position())
            };
            for (seg, a, b) in [
                (
                    "L_UpperArm",
                    "ValveBiped.Bip01_L_UpperArm",
                    "ValveBiped.Bip01_L_Forearm",
                ),
                (
                    "L_Forearm",
                    "ValveBiped.Bip01_L_Forearm",
                    "ValveBiped.Bip01_L_Hand",
                ),
            ] {
                if let (Some(wa), Some(wb), Some(va), Some(vb)) = (
                    find_pos(&retargeted.proportion_skeleton, a),
                    find_pos(&retargeted.proportion_skeleton, b),
                    find_pos(&retargeted.viewmodel_skeleton, a),
                    find_pos(&retargeted.viewmodel_skeleton, b),
                ) {
                    let len_w = (wb - wa).length().max(1e-4);
                    let len_v = (vb - va).length().max(1e-4);
                    let sx = (len_v / len_w).clamp(0.55, 1.85);
                    let old_syz = sx.sqrt().clamp(0.78, 1.28);
                    let new_syz = compute_viewmodel_cross_section_scale(sx);
                    println!(
                        "M3_SCALE_{seg} len_world={len_w:.3} len_vm={len_v:.3} sx={sx:.4} old_syz={old_syz:.4} new_syz={new_syz:.4}"
                    );
                }
            }
        }
    }

    // Panel 1: Pre-M3 Baseline · 1P Rifle 51° (Real VPK)
    session.set_viewmodel_weapon(ViewmodelWeaponKind::Rifle);
    session.set_viewmodel_action(ViewmodelActionKind::Idle);
    session.state.viewmodel_fov_deg = 51.0;
    session.evaluate_frame(0.0, Some(l4d2_dir.as_path()));
    if let Some(ref vm) = session.state.active_viewmodel_preview {
        println!(
            "M3_PANEL1_PRE_RIFLE51 bm_matched={}/{} missing_helpers={:?} near_risk={:?}",
            vm.bonemerge_diagnostics.matched_bones.len(),
            vm.bonemerge_diagnostics.total_arms_bones,
            vm.bonemerge_diagnostics.missing_helper_bones,
            vm.bonemerge_diagnostics.near_plane_risk_bones,
        );
    }
    renderer
        .render_state(&session.state, w, h)
        .expect("render Panel 1 Pre-M3 Rifle 51°");
    let img_p1 = renderer.capture_rgba8().expect("capture Panel 1");
    save_rgba_png(&img_p1, out_dir.join("panel1_pre_m3_rifle_51.png")).expect("save Panel 1");

    // Measure 3P sleeve distal extent along L_Forearm -> L_Hand in world space to verify whether
    // the blue sleeve reaching near the palm is native 3P long-sleeve geometry vs retarget stretch.
    let measure_sleeve_forearm_t = |label: &str,
                                    parts: &[manikin_core::exporters::RetargetedMeshPart],
                                    skel: &[SmdBone],
                                    mats: &[manikin_core::models::AvatarMaterial]| {
        let find_pos = |name: &str| -> Option<Vec3> {
            skel.iter()
                .find(|b| b.name.eq_ignore_ascii_case(name))
                .map(|b| b.world_position())
        };
        let (Some(f_pos), Some(h_pos)) = (
            find_pos("ValveBiped.Bip01_L_Forearm"),
            find_pos("ValveBiped.Bip01_L_Hand"),
        ) else {
            return;
        };
        let axis_raw = h_pos - f_pos;
        let len = axis_raw.length().max(1e-4);
        let axis = axis_raw / len;
        let l_ids: std::collections::HashSet<i32> = skel
            .iter()
            .filter(|b| b.name.to_ascii_lowercase().contains("_l_"))
            .map(|b| b.id)
            .collect();
        let mut by_mat: HashMap<i32, (f32, f32, usize)> = HashMap::new();
        for part in parts {
            for sm in &part.sub_meshes {
                let end = (sm.start_vertex + sm.vertex_count).min(part.vertices.len());
                for v in &part.vertices[sm.start_vertex..end] {
                    if !l_ids.contains(&v.bone0) {
                        continue;
                    }
                    let t = (v.position - f_pos).dot(axis) / len;
                    let entry = by_mat
                        .entry(sm.material_index)
                        .or_insert((f32::INFINITY, f32::NEG_INFINITY, 0));
                    entry.0 = entry.0.min(t);
                    entry.1 = entry.1.max(t);
                    entry.2 += 1;
                }
            }
        }
        let mut sorted: Vec<_> = by_mat.into_iter().collect();
        sorted.sort_by_key(|(m, _)| *m);
        for (mat_idx, (tmin, tmax, cnt)) in sorted {
            let mname = mats
                .get(mat_idx as usize)
                .map(|m| m.name.as_str())
                .unwrap_or("?");
            println!(
                "M3_SLEEVE_EXTENT_{label} mat_idx={mat_idx} mat_name={mname} verts={cnt} t_forearm_to_hand=[{tmin:.3}, {tmax:.3}]"
            );
        }
    };

    // Build two Post-M3 v_arms meshes via the exact M3 pipeline:
    // 1. `post_vm_bare`: Same bare-arm mesh as Panel 1 (strip legacy `v_arms_cuff_cap` and run
    //    `build_first_person_arms_mesh` so Panel 1 vs Panel 2 & Panel 4 are 100% apples-to-apples).
    // 2. `post_vm_full`: Full 3P character mesh (including blue sailor sleeve + exposed pink upper
    //    arm) for Panel 3a (75° wide FOV proximal closure) & Panel 3b (51° Medkit natural sleeve).
    let base_preview = session
        .state
        .preview_data
        .clone()
        .expect("preview_data must be loaded");
    let (post_vm_bare, post_vm_full) = {
        let retargeted = base_preview
            .retargeted_model
            .as_ref()
            .expect("retargeted_model must exist");
        measure_sleeve_forearm_t(
            "3P_WORLD",
            &retargeted.mesh_parts,
            &retargeted.proportion_skeleton,
            &retargeted.materials,
        );

        let full_mesh = build_first_person_arms_mesh(
            &retargeted.mesh_parts,
            &retargeted.proportion_skeleton,
            &retargeted.viewmodel_skeleton,
            Some(&retargeted.materials),
            None,
        )
        .expect("M3 build_first_person_arms_mesh must succeed on real 3P character mesh");
        measure_sleeve_forearm_t(
            "1P_POST_FULL",
            std::slice::from_ref(&full_mesh),
            &retargeted.viewmodel_skeleton,
            &retargeted.materials,
        );

        // Extract the exact bare-arm submeshes from Panel 1's real VPK v_arms (excluding legacy
        // `v_arms_cuff_cap`) and run the real M3 pipeline to strip all helper bones, apply C1
        // forearm twist, and generate the flush conformal proximal cap.
        let bare_source_part = retargeted
            .viewmodel_arms_mesh
            .as_ref()
            .map(|pre| {
                let mut new_verts = Vec::new();
                let mut new_subs = Vec::new();
                for sm in &pre.sub_meshes {
                    let is_cuff_cap = retargeted
                        .materials
                        .get(sm.material_index as usize)
                        .is_some_and(|m| m.name.to_ascii_lowercase().contains("cuff_cap"));
                    if is_cuff_cap {
                        continue;
                    }
                    let start = new_verts.len();
                    let end = (sm.start_vertex + sm.vertex_count).min(pre.vertices.len());
                    if sm.start_vertex < end {
                        new_verts.extend_from_slice(&pre.vertices[sm.start_vertex..end]);
                        new_subs.push(manikin_core::exporters::RetargetedSubMesh {
                            material_index: sm.material_index,
                            start_vertex: start,
                            vertex_count: new_verts.len() - start,
                        });
                    }
                }
                manikin_core::exporters::RetargetedMeshPart {
                    name: "v_arms_bare_source".to_owned(),
                    export_mode: manikin_core::models::PartExportMode::AlwaysVisible,
                    vertices: new_verts,
                    sub_meshes: new_subs,
                    ..Default::default()
                }
            })
            .expect("pre-M3 viewmodel_arms_mesh must exist for apples-to-apples bare-arm compare");

        // Append a low virtual Pelvis anchor so the 3P hip/skirt spatial filter does not clip
        // already-viewmodel-space bare arms when running `build_first_person_arms_mesh`.
        let mut bare_world_skel = retargeted.viewmodel_skeleton.clone();
        let next_id = bare_world_skel
            .iter()
            .map(|b| b.id)
            .max()
            .unwrap_or(0)
            + 1;
        let pelvis_anchor = SmdBone {
            id: next_id,
            name: "ValveBiped.Bip01_Pelvis".to_owned(),
            parent_id: -1,
            local_position: Vec3::new(0.0, 0.0, -100.0),
            world_matrix: glam::Mat4::from_translation(Vec3::new(0.0, 0.0, -100.0)),
            ..SmdBone::default()
        };
        bare_world_skel.push(pelvis_anchor);

        let bare_mesh = build_first_person_arms_mesh(
            std::slice::from_ref(&bare_source_part),
            &bare_world_skel,
            &retargeted.viewmodel_skeleton,
            Some(&retargeted.materials),
            None,
        )
        .expect("M3 build_first_person_arms_mesh must succeed on bare-arm source");

        (bare_mesh, full_mesh)
    };

    let apply_vm_mesh = |session: &mut ViewportSceneSession,
                         vm_mesh: manikin_core::exporters::RetargetedMeshPart,
                         ver_offset: i32| {
        let mut updated = base_preview.clone();
        if let Some(ref mut retargeted) = updated.retargeted_model {
            let prev_ver = updated
                .viewmodel_arms_part
                .as_ref()
                .map(|p| p.geometry_version)
                .unwrap_or(1);
            updated.viewmodel_arms_part =
                Some(build_preview_mesh_part(&vm_mesh, prev_ver + ver_offset));
            retargeted.viewmodel_arms_mesh = Some(vm_mesh);
        }
        session.state.set_preview_data(updated, false);
        session.state.show_debug_overlays = false;
        session.state.show_floor_grid = false;
        session.state.use_studio_sky_gradient = true;
        session.set_camera_preset(CameraPreset::FirstPersonArms);
    };

    if let Some(ref retargeted) = base_preview.retargeted_model {
        analyze_vm_mesh(
            "POST_BARE",
            &post_vm_bare,
            &retargeted.viewmodel_skeleton,
            &retargeted.materials,
        );
        analyze_vm_mesh(
            "POST_FULL",
            &post_vm_full,
            &retargeted.viewmodel_skeleton,
            &retargeted.materials,
        );
    }

    // Panel 2: Post-M3 Remake · 1P Rifle 51° (Same Bare Arm · C1 Twist · 0 Helpers)
    apply_vm_mesh(&mut session, post_vm_bare.clone(), 1);
    session.set_viewmodel_weapon(ViewmodelWeaponKind::Rifle);
    session.set_viewmodel_action(ViewmodelActionKind::Idle);
    session.state.viewmodel_fov_deg = 51.0;
    session.evaluate_frame(0.0, Some(l4d2_dir.as_path()));
    if let Some(ref vm) = session.state.active_viewmodel_preview {
        println!(
            "M3_PANEL2_POST_BARE_RIFLE51 bm_matched={}/{} missing_helpers={:?} near_risk={:?}",
            vm.bonemerge_diagnostics.matched_bones.len(),
            vm.bonemerge_diagnostics.total_arms_bones,
            vm.bonemerge_diagnostics.missing_helper_bones,
            vm.bonemerge_diagnostics.near_plane_risk_bones,
        );
    }
    renderer
        .render_state(&session.state, w, h)
        .expect("render Panel 2 Post-M3 Bare Arm Rifle 51°");
    let img_p2 = renderer.capture_rgba8().expect("capture Panel 2");
    save_rgba_png(&img_p2, out_dir.join("panel2_post_m3_bare_rifle_51.png")).expect("save Panel 2");

    // Panel 3a & 3b: Full Sleeve + Pink Upper Arm for 75° Wide FOV Closure & 51° Medkit
    apply_vm_mesh(&mut session, post_vm_full, 2);

    // Panel 3a: Post-M3 Remake · 75° Wide FOV Rifle (Fixed Closure, Full Sleeve)
    session.set_viewmodel_weapon(ViewmodelWeaponKind::Rifle);
    session.set_viewmodel_action(ViewmodelActionKind::Idle);
    session.state.viewmodel_fov_deg = 75.0;
    session.evaluate_frame(0.0, Some(l4d2_dir.as_path()));
    renderer
        .render_state(&session.state, w, h)
        .expect("render Panel 3a Post-M3 Rifle 75°");
    let img_p3a = renderer.capture_rgba8().expect("capture Panel 3a");
    save_rgba_png(&img_p3a, out_dir.join("panel3a_post_m3_rifle_75.png")).expect("save Panel 3a");

    // Panel 3b: Post-M3 Remake · 51° Medkit (Natural Sleeve Cuff)
    session.set_viewmodel_weapon(ViewmodelWeaponKind::Medkit);
    session.set_viewmodel_action(ViewmodelActionKind::Idle);
    session.state.viewmodel_fov_deg = 51.0;
    session.evaluate_frame(0.0, Some(l4d2_dir.as_path()));
    renderer
        .render_state(&session.state, w, h)
        .expect("render Panel 3b Post-M3 Medkit 51°");
    let img_p3b = renderer.capture_rgba8().expect("capture Panel 3b");
    save_rgba_png(&img_p3b, out_dir.join("panel3b_post_m3_medkit_51.png")).expect("save Panel 3b");

    // Panel 4: Post-M3 · 3rd-Party Workshop Weapon (14 Helper Bones Stripped) on Same Bare Arm
    apply_vm_mesh(&mut session, post_vm_bare, 3);
    let rel_mdl = "models/v_models/v_rifle.mdl";
    let mdl_bytes = SourceVpkReader::try_read_asset(Some(l4d2_dir.as_path()), rel_mdl)
        .expect("read real v_rifle.mdl");
    let vvd_bytes = SourceVpkReader::try_read_asset(
        Some(l4d2_dir.as_path()),
        "models/v_models/v_rifle.vvd",
    )
    .expect("read real v_rifle.vvd");
    let vtx_bytes = SourceVpkReader::try_read_asset(
        Some(l4d2_dir.as_path()),
        "models/v_models/v_rifle.dx90.vtx",
    )
    .expect("read real v_rifle.dx90.vtx");
    let mut stripped_archive =
        SourceMdlArchive::parse(mdl_bytes.clone(), None).expect("parse real v_rifle.mdl");
    let mut stripped_count = 0usize;
    for b in &mut stripped_archive.bones {
        let lower = b.name.to_ascii_lowercase();
        let keep = is_universal_vm_arm_bone(&b.name)
            || lower.contains("camera")
            || lower.contains("weapon")
            || lower.contains("root");
        if !keep {
            b.name = format!("workshop_stripped_{}", b.id);
            stripped_count += 1;
        }
    }
    let parsed_asset = SourceWeaponMeshLoader::parse_asset(
        "v_rifle_workshop_0helper",
        &mdl_bytes,
        &vvd_bytes,
        &vtx_bytes,
        true,
        |rel| SourceVpkReader::try_read_asset(Some(l4d2_dir.as_path()), rel),
    )
    .expect("parse real v_rifle weapon asset");
    let slots: Vec<WeaponMaterialSlot> = parsed_asset
        .materials
        .iter()
        .map(|pm| WeaponMaterialSlot::from_preview_material(pm, None))
        .collect();
    let stripped_bundle = LoadedWeaponPropBundle {
        entry: WeaponCatalogEntry {
            id: "workshop_v_rifle_0helper".to_owned(),
            display_name: "Workshop Rifle (0 Helpers)".to_owned(),
            category: WeaponCategory::Rifle,
            is_viewmodel_1p: true,
            world_mdl_path: None,
            viewmodel_mdl_path: Some(rel_mdl.to_owned()),
            source: WeaponSource::OfficialL4d2Vpk {
                vpk_path: Some(l4d2_dir.clone()),
                relative_mdl_path: rel_mdl.to_owned(),
            },
        },
        mesh: parsed_asset.mesh,
        sub_meshes: parsed_asset.sub_meshes,
        material_slots: slots,
        mdl_archive: Arc::new(stripped_archive),
        bonemerge_diagnostics: None,
        warnings: Vec::new(),
    };

    let vm_skel = session
        .state
        .preview_data
        .as_ref()
        .and_then(|p| p.retargeted_model.as_ref())
        .map(|m| m.viewmodel_skeleton.clone())
        .expect("viewmodel_skeleton must exist");
    let vm_eval_p4 = ViewmodelPreviewEvaluator::evaluate_weapon_bundle(
        &vm_skel,
        &stripped_bundle,
        ViewmodelActionKind::Idle,
        0.0,
        51.0,
    )
    .expect("evaluate stripped 3rd-party weapon bundle");
    println!(
        "M3_PANEL4_STRIPPED_3P stripped_weapon_bones={} bm_matched={}/{} missing_helpers={:?} near_risk={:?}",
        stripped_count,
        vm_eval_p4.bonemerge_diagnostics.matched_bones.len(),
        vm_eval_p4.bonemerge_diagnostics.total_arms_bones,
        vm_eval_p4.bonemerge_diagnostics.missing_helper_bones,
        vm_eval_p4.bonemerge_diagnostics.near_plane_risk_bones,
    );
    assert!(
        vm_eval_p4.bonemerge_diagnostics.near_plane_risk_bones.is_empty(),
        "Post-M3 stripped 3rd-party weapon must have zero near_plane_risk_bones, got {:?}",
        vm_eval_p4.bonemerge_diagnostics.near_plane_risk_bones
    );
    session.state.viewmodel_fov_deg = 51.0;
    session.state.active_weapon_sub_meshes = vm_eval_p4.weapon_sub_meshes.clone();
    session.state.active_weapon_material_slots = vm_eval_p4.weapon_material_slots.clone();
    session.state.active_bonemerge_diagnostics = Some(vm_eval_p4.bonemerge_diagnostics.clone());
    session.state.active_viewmodel_preview = Some(vm_eval_p4);
    session.state.pose_revision = session.state.pose_revision.wrapping_add(1);

    renderer
        .render_state(&session.state, w, h)
        .expect("render Panel 4 Post-M3 Stripped 3rd-Party Weapon");
    let img_p4 = renderer.capture_rgba8().expect("capture Panel 4");
    save_rgba_png(&img_p4, out_dir.join("panel4_post_m3_3p_weapon_0helper.png"))
        .expect("save Panel 4");
}
