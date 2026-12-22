//! Cross-platform `wgpu` 3D Anime Viewport Renderer & Offscreen Capture Session.
//!
//! Runs identically on macOS (Metal) and Windows (DX12 hardware with automatic WARP software
//! fallback):
//! - Offscreen `Rgba8Unorm` color render target (with a zero-copy `Rgba8UnormSrgb` view for
//!   `egui_wgpu::Renderer::register_native_texture` so `egui.wgsl` displays exact sRGB tones)
//! - `Depth24Plus` depth buffer
//! - 3-Pass anime shading (`Opaque` -> `$alphatest` cutout -> `$translucent` / `$additive`),
//!   `$nocull` / back / front culling, `$basetexture`, `$bumpmap`, `lightwarp_anime` 1D LUT,
//!   indoor/outdoor presets, optional wireframe overlay, and `LineShader` studio guides
//! - `capture_rgba8()`, `encode_png_bytes()`, `save_png()`, and `render_vgui_portrait_png()`

use std::collections::{BTreeMap, HashMap};
use std::future::Future;
use std::path::Path;
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::task::{Context, Poll, Wake, Waker};
use std::thread::{self, Thread};

use bytemuck::bytes_of;
use eframe::wgpu;
use glam::{Mat4, Vec3, Vec4};
use image::RgbaImage;
use manikin_core::models::{MaterialAlphaMode, MaterialCullMode, PartExportMode};
use manikin_core::source_engine::{
    AvatarPreviewData, FacialExpressionPreset, PreviewMaterial, PreviewSubMesh, SourceWeaponMesh,
    ViewmodelCameraSpec, WeaponMaterialSlot,
};

use super::camera::{
    build_first_person_viewmodel_camera, build_portrait_capture_camera, CameraMatrices,
};
use super::png_codec::{decode_png_to_rgba, rgba_image_to_png_bytes, save_rgba_png};
use super::scene::{
    build_deformed_and_skinned_vertices, build_floor_and_reference_lines,
    build_foreground_guide_lines, build_sorted_draw_list, classify_preview_material,
    compute_submesh_centroids, generate_anime_lightwarp_lut_rgba, get_attachment_tint,
    skin_viewmodel_arms_vertices, GpuMeshVertex, LineConstantBuffer, LineVertex,
    MaterialRenderPass, MeshConstantBuffer, Portrait3DCaptureRequest, PreviewLightingMode,
    ResolvedMaterialFlags, SkyConstantBuffer, ViewportRenderState, ViewportSceneSession,
    LINE_SHADER_WGSL, MESH_SHADER_WGSL, PORTRAIT_CLEAR_COLOR, SKY_GRADIENT_SHADER_WGSL,
    STUDIO_SKY_BOTTOM_COLOR, STUDIO_SKY_TOP_COLOR, VIEWPORT_CLEAR_COLOR,
};
use super::ViewportError;

/// Minimal zero-dependency blocking executor for short `wgpu` initialization / map futures.
pub fn block_on_wgpu<F: Future>(future: F) -> F::Output {
    struct ThreadWaker(Thread);
    impl Wake for ThreadWaker {
        fn wake(self: Arc<Self>) {
            self.0.unpark();
        }
        fn wake_by_ref(self: &Arc<Self>) {
            self.0.unpark();
        }
    }

    let waker = Waker::from(Arc::new(ThreadWaker(thread::current())));
    let mut cx = Context::from_waker(&waker);
    let mut pinned = Box::pin(future);
    loop {
        match Pin::as_mut(&mut pinned).poll(&mut cx) {
            Poll::Ready(val) => return val,
            Poll::Pending => thread::park(),
        }
    }
}

/// Returns preferred `wgpu::Backends` for the current platform (DX12 on Windows so hardware DX12
/// and Microsoft WARP software fallback both work cleanly; Metal on macOS; honors `WGPU_BACKEND`).
pub fn preferred_wgpu_backends() -> wgpu::Backends {
    if let Some(env_backends) = wgpu::util::backend_bits_from_env() {
        return env_backends;
    }
    #[cfg(target_os = "windows")]
    {
        wgpu::Backends::DX12
    }
    #[cfg(not(target_os = "windows"))]
    {
        wgpu::Backends::PRIMARY
    }
}

/// Builds a `wgpu::DeviceDescriptor` compatible with both hardware GPUs and WARP software adapters,
/// opportunistically enabling `POLYGON_MODE_LINE` for wireframe overlays when supported.
pub fn build_device_descriptor(adapter: &wgpu::Adapter) -> wgpu::DeviceDescriptor<'static> {
    let mut required_features = wgpu::Features::empty();
    if adapter.features().contains(wgpu::Features::POLYGON_MODE_LINE) {
        required_features |= wgpu::Features::POLYGON_MODE_LINE;
    }
    wgpu::DeviceDescriptor {
        label: Some("manikin_wgpu_device"),
        required_features,
        required_limits: wgpu::Limits::downlevel_webgl2_defaults()
            .using_resolution(adapter.limits()),
        memory_hints: wgpu::MemoryHints::default(),
    }
}

/// Creates a standalone headless `(wgpu::Device, wgpu::Queue, wgpu::AdapterInfo)` with automatic
/// hardware -> software (WARP) fallback. Used by `--verify-ui` and headless unit/integration tests.
pub fn create_headless_wgpu_device(
) -> Result<(Arc<wgpu::Device>, Arc<wgpu::Queue>, wgpu::AdapterInfo), ViewportError> {
    let backends = preferred_wgpu_backends();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends,
        ..Default::default()
    });

    let adapter = block_on_wgpu(async {
        if let Some(hw) = instance
            .request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::HighPerformance,
                compatible_surface: None,
                force_fallback_adapter: false,
            })
            .await
        {
            return Some(hw);
        }
        instance
            .request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::LowPower,
                compatible_surface: None,
                force_fallback_adapter: true,
            })
            .await
    })
    .ok_or_else(|| {
        ViewportError::DeviceCreation(format!(
            "No compatible wgpu adapter found (backends={backends:?})"
        ))
    })?;

    let info = adapter.get_info();
    let desc = build_device_descriptor(&adapter);
    let (device, queue) = block_on_wgpu(adapter.request_device(&desc, None))
        .map_err(|e| ViewportError::DeviceCreation(format!("request_device failed: {e}")))?;

    Ok((Arc::new(device), Arc::new(queue), info))
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
enum MeshBlendMode {
    Opaque,
    Alpha,
    Additive,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct MeshPipelineKey {
    blend: MeshBlendMode,
    cull: MaterialCullMode,
    wireframe: bool,
}

impl std::hash::Hash for MeshPipelineKey {
    fn hash<H: std::hash::Hasher>(&self, state: &mut H) {
        self.blend.hash(state);
        let cull_tag: u8 = match self.cull {
            MaterialCullMode::Off => 0,
            MaterialCullMode::Back => 1,
            MaterialCullMode::Front => 2,
        };
        cull_tag.hash(state);
        self.wireframe.hash(state);
    }
}

struct GpuMaterialSlot {
    flags: ResolvedMaterialFlags,
    has_albedo: bool,
    has_lightwarp: bool,
    has_bump: bool,
    bind_group: wgpu::BindGroup,
}

struct GpuPartBuffer {
    name: String,
    default_mode: PartExportMode,
    vertex_buffer: Option<wgpu::Buffer>,
    vertex_capacity: usize,
    vertex_count: usize,
    sub_meshes: Vec<PreviewSubMesh>,
    submesh_centroids: Vec<Vec3>,
}

enum DrawVertexSource {
    Part(usize),
    ViewmodelArms,
    PropBuffer,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum DrawMaterialSource {
    Fallback,
    Character(i32),
    Weapon(i32),
}

struct ScheduledMeshDraw {
    source: DrawVertexSource,
    start_vertex: u32,
    vertex_count: u32,
    material_source: DrawMaterialSource,
    pipeline_key: MeshPipelineKey,
    uniform_offset: u32,
}

/// Cross-platform `wgpu` 3D Anime Studio Viewport Renderer for Manikin.
pub struct Viewport3DRenderer {
    device: Arc<wgpu::Device>,
    queue: Arc<wgpu::Queue>,
    supports_wireframe_polygon: bool,

    // Offscreen render targets (Rgba8Unorm render + Rgba8UnormSrgb egui view + Depth24Plus)
    width: u32,
    height: u32,
    target_generation: u64,
    color_texture: Option<wgpu::Texture>,
    color_render_view: Option<wgpu::TextureView>,
    color_egui_view: Option<wgpu::TextureView>,
    depth_texture: Option<wgpu::Texture>,
    depth_view: Option<wgpu::TextureView>,

    // Pipelines & bind group layouts
    sky_pipeline: wgpu::RenderPipeline,
    _sky_uniform_buf: wgpu::Buffer,
    sky_bind_group: wgpu::BindGroup,

    line_pipeline_depth: wgpu::RenderPipeline,
    line_pipeline_overlay: wgpu::RenderPipeline,
    line_uniform_buf: wgpu::Buffer,
    line_bind_group: wgpu::BindGroup,

    mesh_uniform_bgl: wgpu::BindGroupLayout,
    mesh_material_bgl: wgpu::BindGroupLayout,
    mesh_pipelines: HashMap<MeshPipelineKey, wgpu::RenderPipeline>,
    mesh_uniform_stride: usize,
    mesh_uniform_capacity_slots: usize,
    mesh_uniform_buf: wgpu::Buffer,
    mesh_uniform_bg: wgpu::BindGroup,

    // Samplers & built-in fallback textures
    samp_linear_wrap: wgpu::Sampler,
    samp_linear_clamp: wgpu::Sampler,
    white_albedo_view: wgpu::TextureView,
    flat_normal_view: wgpu::TextureView,
    anime_lightwarp_view: wgpu::TextureView,
    fallback_material_bg: wgpu::BindGroup,

    // Cached GPU scene assets
    materials: HashMap<i32, GpuMaterialSlot>,
    weapon_materials: HashMap<i32, GpuMaterialSlot>,
    synced_weapon_materials_fingerprint: Option<u64>,
    parts: Vec<GpuPartBuffer>,
    viewmodel_arms_part: Option<GpuPartBuffer>,
    line_vb: Option<wgpu::Buffer>,
    line_vb_capacity: usize,
    prop_vb: Option<wgpu::Buffer>,
    prop_vb_capacity: usize,

    // Reusable CPU staging buffer for dynamic mesh uniforms
    uniform_staging: Vec<u8>,

    synced_material_revision: u64,
    synced_geometry_revision: u64,
    synced_pose_revision: u64,
    synced_portrait_bind_pose_override: bool,
}

impl Viewport3DRenderer {
    /// Creates a new [`Viewport3DRenderer`] sharing the provided `wgpu::Device` and `wgpu::Queue`
    /// (for example from `eframe::CreationContext::wgpu_render_state` or headless initialization).
    pub fn new(device: Arc<wgpu::Device>, queue: Arc<wgpu::Queue>) -> Self {
        let supports_wireframe_polygon = device
            .features()
            .contains(wgpu::Features::POLYGON_MODE_LINE);

        let min_align = device
            .limits()
            .min_uniform_buffer_offset_alignment
            .max(256) as usize;
        let mesh_uniform_stride = align_up(std::mem::size_of::<MeshConstantBuffer>(), min_align);

        let samp_linear_wrap = device.create_sampler(&wgpu::SamplerDescriptor {
            label: Some("manikin_linear_wrap"),
            address_mode_u: wgpu::AddressMode::Repeat,
            address_mode_v: wgpu::AddressMode::Repeat,
            address_mode_w: wgpu::AddressMode::Repeat,
            mag_filter: wgpu::FilterMode::Linear,
            min_filter: wgpu::FilterMode::Linear,
            mipmap_filter: wgpu::FilterMode::Linear,
            ..Default::default()
        });
        let samp_linear_clamp = device.create_sampler(&wgpu::SamplerDescriptor {
            label: Some("manikin_linear_clamp"),
            address_mode_u: wgpu::AddressMode::ClampToEdge,
            address_mode_v: wgpu::AddressMode::ClampToEdge,
            address_mode_w: wgpu::AddressMode::ClampToEdge,
            mag_filter: wgpu::FilterMode::Linear,
            min_filter: wgpu::FilterMode::Linear,
            mipmap_filter: wgpu::FilterMode::Linear,
            ..Default::default()
        });

        let white_albedo_view =
            create_rgba8_texture_view(&device, &queue, 1, 1, &[255, 255, 255, 255], "white_fallback");
        let flat_normal_view = create_rgba8_texture_view(
            &device,
            &queue,
            1,
            1,
            &[128, 128, 255, 255],
            "flat_normal_fallback",
        );
        let lut_rgba = generate_anime_lightwarp_lut_rgba(256);
        let anime_lightwarp_view =
            create_rgba8_texture_view(&device, &queue, 256, 1, &lut_rgba, "lightwarp_anime_lut");

        // --- Sky pipeline ---
        let sky_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("manikin_sky_wgsl"),
            source: wgpu::ShaderSource::Wgsl(SKY_GRADIENT_SHADER_WGSL.into()),
        });
        let sky_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("manikin_sky_bgl"),
            entries: &[wgpu::BindGroupLayoutEntry {
                binding: 0,
                visibility: wgpu::ShaderStages::FRAGMENT,
                ty: wgpu::BindingType::Buffer {
                    ty: wgpu::BufferBindingType::Uniform,
                    has_dynamic_offset: false,
                    min_binding_size: wgpu::BufferSize::new(
                        std::mem::size_of::<SkyConstantBuffer>() as u64,
                    ),
                },
                count: None,
            }],
        });
        let sky_pl = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("manikin_sky_pl"),
            bind_group_layouts: &[&sky_bgl],
            push_constant_ranges: &[],
        });
        let sky_pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("manikin_sky_pipeline"),
            layout: Some(&sky_pl),
            vertex: wgpu::VertexState {
                module: &sky_shader,
                entry_point: "vs_main",
                compilation_options: Default::default(),
                buffers: &[],
            },
            fragment: Some(wgpu::FragmentState {
                module: &sky_shader,
                entry_point: "fs_main",
                compilation_options: Default::default(),
                targets: &[Some(wgpu::ColorTargetState {
                    format: wgpu::TextureFormat::Rgba8Unorm,
                    blend: Some(wgpu::BlendState::REPLACE),
                    write_mask: wgpu::ColorWrites::ALL,
                })],
            }),
            primitive: wgpu::PrimitiveState {
                topology: wgpu::PrimitiveTopology::TriangleList,
                front_face: wgpu::FrontFace::Ccw,
                cull_mode: None,
                ..Default::default()
            },
            depth_stencil: Some(wgpu::DepthStencilState {
                format: wgpu::TextureFormat::Depth24Plus,
                depth_write_enabled: false,
                depth_compare: wgpu::CompareFunction::Always,
                stencil: wgpu::StencilState::default(),
                bias: wgpu::DepthBiasState::default(),
            }),
            multisample: wgpu::MultisampleState::default(),
            multiview: None,
            cache: None,
        });
        let sky_uniform_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("manikin_sky_ub"),
            size: std::mem::size_of::<SkyConstantBuffer>() as u64,
            usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });
        let sky_defaults = SkyConstantBuffer {
            top_color: STUDIO_SKY_TOP_COLOR,
            bottom_color: STUDIO_SKY_BOTTOM_COLOR,
        };
        queue.write_buffer(&sky_uniform_buf, 0, bytes_of(&sky_defaults));
        let sky_bind_group = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("manikin_sky_bg"),
            layout: &sky_bgl,
            entries: &[wgpu::BindGroupEntry {
                binding: 0,
                resource: sky_uniform_buf.as_entire_binding(),
            }],
        });

        // --- Line pipelines ---
        let line_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("manikin_line_wgsl"),
            source: wgpu::ShaderSource::Wgsl(LINE_SHADER_WGSL.into()),
        });
        let line_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("manikin_line_bgl"),
            entries: &[wgpu::BindGroupLayoutEntry {
                binding: 0,
                visibility: wgpu::ShaderStages::VERTEX,
                ty: wgpu::BindingType::Buffer {
                    ty: wgpu::BufferBindingType::Uniform,
                    has_dynamic_offset: false,
                    min_binding_size: wgpu::BufferSize::new(
                        std::mem::size_of::<LineConstantBuffer>() as u64,
                    ),
                },
                count: None,
            }],
        });
        let line_pl = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("manikin_line_pl"),
            bind_group_layouts: &[&line_bgl],
            push_constant_ranges: &[],
        });
        let line_vb_layout = wgpu::VertexBufferLayout {
            array_stride: std::mem::size_of::<LineVertex>() as u64,
            step_mode: wgpu::VertexStepMode::Vertex,
            attributes: &[
                wgpu::VertexAttribute {
                    offset: 0,
                    shader_location: 0,
                    format: wgpu::VertexFormat::Float32x3,
                },
                wgpu::VertexAttribute {
                    offset: 12,
                    shader_location: 1,
                    format: wgpu::VertexFormat::Float32x4,
                },
            ],
        };
        let create_line_pipeline = |label: &str, depth_tested: bool| {
            device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
                label: Some(label),
                layout: Some(&line_pl),
                vertex: wgpu::VertexState {
                    module: &line_shader,
                    entry_point: "vs_main",
                    compilation_options: Default::default(),
                    buffers: std::slice::from_ref(&line_vb_layout),
                },
                fragment: Some(wgpu::FragmentState {
                    module: &line_shader,
                    entry_point: "fs_main",
                    compilation_options: Default::default(),
                    targets: &[Some(wgpu::ColorTargetState {
                        format: wgpu::TextureFormat::Rgba8Unorm,
                        blend: Some(straight_alpha_blend()),
                        write_mask: wgpu::ColorWrites::ALL,
                    })],
                }),
                primitive: wgpu::PrimitiveState {
                    topology: wgpu::PrimitiveTopology::LineList,
                    front_face: wgpu::FrontFace::Ccw,
                    cull_mode: None,
                    ..Default::default()
                },
                depth_stencil: Some(wgpu::DepthStencilState {
                    format: wgpu::TextureFormat::Depth24Plus,
                    depth_write_enabled: false,
                    depth_compare: if depth_tested {
                        wgpu::CompareFunction::LessEqual
                    } else {
                        wgpu::CompareFunction::Always
                    },
                    stencil: wgpu::StencilState::default(),
                    bias: wgpu::DepthBiasState::default(),
                }),
                multisample: wgpu::MultisampleState::default(),
                multiview: None,
                cache: None,
            })
        };
        let line_pipeline_depth = create_line_pipeline("manikin_line_depth", true);
        let line_pipeline_overlay = create_line_pipeline("manikin_line_overlay", false);

        let line_uniform_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("manikin_line_ub"),
            size: std::mem::size_of::<LineConstantBuffer>() as u64,
            usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });
        let line_bind_group = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("manikin_line_bg"),
            layout: &line_bgl,
            entries: &[wgpu::BindGroupEntry {
                binding: 0,
                resource: line_uniform_buf.as_entire_binding(),
            }],
        });

        // --- Mesh pipelines ---
        let mesh_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("manikin_mesh_wgsl"),
            source: wgpu::ShaderSource::Wgsl(MESH_SHADER_WGSL.into()),
        });
        let mesh_uniform_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("manikin_mesh_uniform_bgl"),
            entries: &[wgpu::BindGroupLayoutEntry {
                binding: 0,
                visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
                ty: wgpu::BindingType::Buffer {
                    ty: wgpu::BufferBindingType::Uniform,
                    has_dynamic_offset: true,
                    min_binding_size: wgpu::BufferSize::new(
                        std::mem::size_of::<MeshConstantBuffer>() as u64,
                    ),
                },
                count: None,
            }],
        });
        let mesh_material_bgl =
            device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
                label: Some("manikin_mesh_material_bgl"),
                entries: &[
                    wgpu::BindGroupLayoutEntry {
                        binding: 0,
                        visibility: wgpu::ShaderStages::FRAGMENT,
                        ty: wgpu::BindingType::Texture {
                            sample_type: wgpu::TextureSampleType::Float { filterable: true },
                            view_dimension: wgpu::TextureViewDimension::D2,
                            multisampled: false,
                        },
                        count: None,
                    },
                    wgpu::BindGroupLayoutEntry {
                        binding: 1,
                        visibility: wgpu::ShaderStages::FRAGMENT,
                        ty: wgpu::BindingType::Texture {
                            sample_type: wgpu::TextureSampleType::Float { filterable: true },
                            view_dimension: wgpu::TextureViewDimension::D2,
                            multisampled: false,
                        },
                        count: None,
                    },
                    wgpu::BindGroupLayoutEntry {
                        binding: 2,
                        visibility: wgpu::ShaderStages::FRAGMENT,
                        ty: wgpu::BindingType::Texture {
                            sample_type: wgpu::TextureSampleType::Float { filterable: true },
                            view_dimension: wgpu::TextureViewDimension::D2,
                            multisampled: false,
                        },
                        count: None,
                    },
                    wgpu::BindGroupLayoutEntry {
                        binding: 3,
                        visibility: wgpu::ShaderStages::FRAGMENT,
                        ty: wgpu::BindingType::Sampler(wgpu::SamplerBindingType::Filtering),
                        count: None,
                    },
                    wgpu::BindGroupLayoutEntry {
                        binding: 4,
                        visibility: wgpu::ShaderStages::FRAGMENT,
                        ty: wgpu::BindingType::Sampler(wgpu::SamplerBindingType::Filtering),
                        count: None,
                    },
                ],
            });
        let mesh_pl = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("manikin_mesh_pl"),
            bind_group_layouts: &[&mesh_uniform_bgl, &mesh_material_bgl],
            push_constant_ranges: &[],
        });

        let mesh_vb_layout = wgpu::VertexBufferLayout {
            array_stride: std::mem::size_of::<GpuMeshVertex>() as u64,
            step_mode: wgpu::VertexStepMode::Vertex,
            attributes: &[
                wgpu::VertexAttribute {
                    offset: 0,
                    shader_location: 0,
                    format: wgpu::VertexFormat::Float32x3,
                },
                wgpu::VertexAttribute {
                    offset: 12,
                    shader_location: 1,
                    format: wgpu::VertexFormat::Float32x3,
                },
                wgpu::VertexAttribute {
                    offset: 24,
                    shader_location: 2,
                    format: wgpu::VertexFormat::Float32x2,
                },
            ],
        };

        let mut mesh_pipelines = HashMap::new();
        for cull in [
            MaterialCullMode::Off,
            MaterialCullMode::Back,
            MaterialCullMode::Front,
        ] {
            for blend in [
                MeshBlendMode::Opaque,
                MeshBlendMode::Alpha,
                MeshBlendMode::Additive,
            ] {
                let key = MeshPipelineKey {
                    blend,
                    cull,
                    wireframe: false,
                };
                mesh_pipelines.insert(
                    key,
                    create_mesh_pipeline(&device, &mesh_pl, &mesh_shader, &mesh_vb_layout, key),
                );
            }
            if supports_wireframe_polygon {
                let key = MeshPipelineKey {
                    blend: MeshBlendMode::Alpha,
                    cull,
                    wireframe: true,
                };
                mesh_pipelines.insert(
                    key,
                    create_mesh_pipeline(&device, &mesh_pl, &mesh_shader, &mesh_vb_layout, key),
                );
            }
        }

        let initial_slots = 64usize;
        let (mesh_uniform_buf, mesh_uniform_bg) = create_dynamic_mesh_uniform_buffer(
            &device,
            &mesh_uniform_bgl,
            mesh_uniform_stride,
            initial_slots,
        );

        let fallback_material_bg = create_material_bind_group(
            &device,
            &mesh_material_bgl,
            &white_albedo_view,
            &anime_lightwarp_view,
            &flat_normal_view,
            &samp_linear_wrap,
            &samp_linear_clamp,
            "fallback_material",
        );

        Self {
            device,
            queue,
            supports_wireframe_polygon,
            width: 0,
            height: 0,
            target_generation: 0,
            color_texture: None,
            color_render_view: None,
            color_egui_view: None,
            depth_texture: None,
            depth_view: None,
            sky_pipeline,
            _sky_uniform_buf: sky_uniform_buf,
            sky_bind_group,
            line_pipeline_depth,
            line_pipeline_overlay,
            line_uniform_buf,
            line_bind_group,
            mesh_uniform_bgl,
            mesh_material_bgl,
            mesh_pipelines,
            mesh_uniform_stride,
            mesh_uniform_capacity_slots: initial_slots,
            mesh_uniform_buf,
            mesh_uniform_bg,
            samp_linear_wrap,
            samp_linear_clamp,
            white_albedo_view,
            flat_normal_view,
            anime_lightwarp_view,
            fallback_material_bg,
            materials: HashMap::new(),
            weapon_materials: HashMap::new(),
            synced_weapon_materials_fingerprint: None,
            parts: Vec::new(),
            viewmodel_arms_part: None,
            line_vb: None,
            line_vb_capacity: 0,
            prop_vb: None,
            prop_vb_capacity: 0,
            uniform_staging: Vec::with_capacity(initial_slots * mesh_uniform_stride),
            synced_material_revision: u64::MAX,
            synced_geometry_revision: u64::MAX,
            synced_pose_revision: u64::MAX,
            synced_portrait_bind_pose_override: false,
        }
    }

    /// Creates a self-contained headless [`Viewport3DRenderer`] (automatic Hardware -> WARP fallback).
    pub fn create_headless() -> Result<Self, ViewportError> {
        let (device, queue, _info) = create_headless_wgpu_device()?;
        Ok(Self::new(device, queue))
    }

    /// Returns the shared `wgpu::Device`.
    #[inline]
    pub fn device(&self) -> &Arc<wgpu::Device> {
        &self.device
    }

    /// Returns the shared `wgpu::Queue`.
    #[inline]
    pub fn queue(&self) -> &Arc<wgpu::Queue> {
        &self.queue
    }

    /// Returns the `Rgba8UnormSrgb` [`wgpu::TextureView`] suitable for direct zero-copy
    /// registration with `egui_wgpu::Renderer::register_native_texture`.
    #[inline]
    pub fn egui_texture_view(&self) -> Option<&wgpu::TextureView> {
        self.color_egui_view.as_ref()
    }

    /// Returns a monotonic counter incremented every time the offscreen color texture is
    /// recreated (e.g. on viewport resize), allowing callers to refresh `egui_wgpu` bind groups
    /// only when needed.
    #[inline]
    pub fn target_generation(&self) -> u64 {
        self.target_generation
    }

    /// Returns the active offscreen render target dimensions `(width, height)`.
    #[inline]
    pub fn render_target_size(&self) -> (u32, u32) {
        (self.width, self.height)
    }

    /// Ensures the offscreen `Rgba8Unorm` color texture (with `Rgba8UnormSrgb` egui view) and
    /// `Depth24Plus` depth buffer match `(width, height)`.
    pub fn ensure_render_targets(&mut self, width: u32, height: u32) {
        let safe_w = width.max(1);
        let safe_h = height.max(1);
        if self.width == safe_w
            && self.height == safe_h
            && self.color_render_view.is_some()
            && self.color_egui_view.is_some()
            && self.depth_view.is_some()
        {
            return;
        }

        let color_texture = self.device.create_texture(&wgpu::TextureDescriptor {
            label: Some("manikin_viewport_color"),
            size: wgpu::Extent3d {
                width: safe_w,
                height: safe_h,
                depth_or_array_layers: 1,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: wgpu::TextureFormat::Rgba8Unorm,
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT
                | wgpu::TextureUsages::TEXTURE_BINDING
                | wgpu::TextureUsages::COPY_SRC,
            view_formats: &[wgpu::TextureFormat::Rgba8UnormSrgb],
        });
        let color_render_view = color_texture.create_view(&wgpu::TextureViewDescriptor {
            label: Some("manikin_viewport_color_unorm_view"),
            format: Some(wgpu::TextureFormat::Rgba8Unorm),
            ..Default::default()
        });
        let color_egui_view = color_texture.create_view(&wgpu::TextureViewDescriptor {
            label: Some("manikin_viewport_color_srgb_view"),
            format: Some(wgpu::TextureFormat::Rgba8UnormSrgb),
            ..Default::default()
        });

        let depth_texture = self.device.create_texture(&wgpu::TextureDescriptor {
            label: Some("manikin_viewport_depth"),
            size: wgpu::Extent3d {
                width: safe_w,
                height: safe_h,
                depth_or_array_layers: 1,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: wgpu::TextureFormat::Depth24Plus,
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT,
            view_formats: &[],
        });
        let depth_view = depth_texture.create_view(&wgpu::TextureViewDescriptor::default());

        self.width = safe_w;
        self.height = safe_h;
        self.target_generation = self.target_generation.wrapping_add(1);
        self.color_texture = Some(color_texture);
        self.color_render_view = Some(color_render_view);
        self.color_egui_view = Some(color_egui_view);
        self.depth_texture = Some(depth_texture);
        self.depth_view = Some(depth_view);
    }

    /// Renders a live [`ViewportSceneSession`] frame into the offscreen `wgpu` target.
    pub fn render_viewport(
        &mut self,
        session: &mut ViewportSceneSession,
        width: u32,
        height: u32,
    ) -> Result<(), ViewportError> {
        self.render_state(&session.state, width, height)
    }

    /// Renders a [`ViewportRenderState`] frame into the offscreen target using either the active
    /// 3P orbit camera or the authentic L4D2 `51°` 1P viewmodel camera.
    pub fn render_state(
        &mut self,
        state: &ViewportRenderState,
        width: u32,
        height: u32,
    ) -> Result<(), ViewportError> {
        let aspect = width.max(1) as f32 / height.max(1) as f32;
        let is_1p_game_cam = state.is_first_person_camera();
        let camera = if is_1p_game_cam {
            let spec = state
                .active_viewmodel_preview
                .as_ref()
                .map(|vm| vm.camera_spec)
                .unwrap_or_else(|| ViewmodelCameraSpec::with_fov(state.viewmodel_fov_deg));
            build_first_person_viewmodel_camera(Some(spec), aspect)
        } else {
            state.camera.build_matrices(aspect)
        };

        self.render_custom_view(
            state,
            &camera,
            width,
            height,
            VIEWPORT_CLEAR_COLOR,
            state.use_studio_sky_gradient,
            !is_1p_game_cam,
            false,
        )
    }

    /// Renders the scene with an explicit camera, clear color, sky gradient flag, overlay flag,
    /// and part-visibility override.
    #[allow(clippy::too_many_arguments)]
    pub fn render_custom_view(
        &mut self,
        state: &ViewportRenderState,
        camera: &CameraMatrices,
        width: u32,
        height: u32,
        clear_color: [f32; 4],
        draw_sky: bool,
        draw_overlays: bool,
        ignore_part_visibility: bool,
    ) -> Result<(), ViewportError> {
        self.ensure_render_targets(width, height);
        self.sync_scene_gpu_resources(state, false);
        self.render_internal(
            state,
            camera,
            clear_color,
            draw_sky,
            draw_overlays,
            ignore_part_visibility,
            false,
        )
    }

    /// Captures a deterministic transparent-background 3D VGUI portrait PNG (e.g. `512x512`).
    pub fn render_vgui_portrait_png(
        &mut self,
        state: &ViewportRenderState,
        request: &Portrait3DCaptureRequest,
        size: u32,
    ) -> Result<Vec<u8>, ViewportError> {
        let preview = state
            .preview_data
            .as_ref()
            .ok_or(ViewportError::NoRenderTarget)?;
        let cap_size = size.clamp(64, 2048);

        let part_modes_hash: HashMap<String, PartExportMode> = state
            .part_modes
            .iter()
            .map(|(k, v)| (k.clone(), *v))
            .collect();
        let cam = build_portrait_capture_camera(
            preview,
            Some(&part_modes_hash),
            &state.camera,
            request.framing_preset,
            request.yaw_offset_deg,
            request.pitch_offset_deg,
            request.extra_zoom,
            cap_size,
            cap_size,
        );

        self.ensure_render_targets(cap_size, cap_size);
        let force_bind_pose = !request.include_current_pose_and_expression;
        self.sync_scene_gpu_resources(state, force_bind_pose);
        self.render_internal(
            state,
            &cam,
            PORTRAIT_CLEAR_COLOR,
            false,
            false,
            false,
            true,
        )?;
        self.encode_png_bytes()
    }

    /// Reads back the latest offscreen `Rgba8Unorm` color texture into a straight `RGBA8888` [`RgbaImage`].
    pub fn capture_rgba8(&self) -> Result<RgbaImage, ViewportError> {
        let texture = self
            .color_texture
            .as_ref()
            .ok_or(ViewportError::NoRenderTarget)?;
        readback_rgba8_texture(&self.device, &self.queue, texture, self.width, self.height)
    }

    /// Encodes the latest offscreen frame into lossless PNG bytes.
    pub fn encode_png_bytes(&self) -> Result<Vec<u8>, ViewportError> {
        let img = self.capture_rgba8()?;
        rgba_image_to_png_bytes(&img)
    }

    /// Captures and writes the latest offscreen frame to `path` as a lossless PNG.
    pub fn save_png(&self, path: impl AsRef<Path>) -> Result<(), ViewportError> {
        let img = self.capture_rgba8()?;
        save_rgba_png(&img, path)
    }

    #[allow(clippy::too_many_arguments)]
    fn render_internal(
        &mut self,
        state: &ViewportRenderState,
        camera: &CameraMatrices,
        clear_color: [f32; 4],
        draw_sky: bool,
        draw_overlays: bool,
        ignore_part_visibility: bool,
        is_portrait_capture: bool,
    ) -> Result<(), ViewportError> {
        let is_first_person = !is_portrait_capture && state.is_first_person_camera();

        // 1. Gather all line batches (bg lines + fg guide lines) into a single upload.
        let bg_lines = if draw_overlays {
            build_floor_and_reference_lines(state)
        } else {
            Vec::new()
        };
        let fg_lines = if draw_overlays && !is_first_person && state.show_debug_overlays {
            build_foreground_guide_lines(state)
        } else {
            Vec::new()
        };
        let bg_line_count = bg_lines.len() as u32;
        let fg_line_count = fg_lines.len() as u32;
        if bg_line_count > 0 || fg_line_count > 0 {
            let mut combined_lines =
                Vec::with_capacity(bg_lines.len().saturating_add(fg_lines.len()));
            combined_lines.extend_from_slice(&bg_lines);
            combined_lines.extend_from_slice(&fg_lines);
            self.upload_line_vertices(&combined_lines);
            let line_ub = LineConstantBuffer {
                world_view_proj: camera.wgpu_view_proj(),
            };
            self.queue
                .write_buffer(&self.line_uniform_buf, 0, bytes_of(&line_ub));
        }

        // 2. Schedule all mesh + prop draws and pack dynamic uniforms into one CPU staging buffer.
        self.uniform_staging.clear();
        let mut scheduled_draws = Vec::new();
        let mut prop_vertices: Vec<GpuMeshVertex> = Vec::new();

        if is_first_person {
            self.schedule_first_person_draws(
                state,
                camera,
                &mut scheduled_draws,
                &mut prop_vertices,
            );
        } else {
            self.schedule_third_person_draws(
                state,
                camera,
                ignore_part_visibility,
                is_portrait_capture,
                &mut scheduled_draws,
                &mut prop_vertices,
            );
        }

        if !prop_vertices.is_empty() {
            self.upload_prop_vertices(&prop_vertices);
        }

        // Upload all per-draw mesh uniforms in a single write_buffer before beginning the render pass.
        if !self.uniform_staging.is_empty() {
            let needed_slots = self.uniform_staging.len() / self.mesh_uniform_stride;
            if needed_slots > self.mesh_uniform_capacity_slots {
                let new_cap = needed_slots.next_power_of_two();
                let (buf, bg) = create_dynamic_mesh_uniform_buffer(
                    &self.device,
                    &self.mesh_uniform_bgl,
                    self.mesh_uniform_stride,
                    new_cap,
                );
                self.mesh_uniform_buf = buf;
                self.mesh_uniform_bg = bg;
                self.mesh_uniform_capacity_slots = new_cap;
            }
            self.queue
                .write_buffer(&self.mesh_uniform_buf, 0, &self.uniform_staging);
        }

        // 3. Record and submit a single RenderPass for sky -> bg lines -> 3-pass meshes -> fg lines.
        let color_view = self
            .color_render_view
            .as_ref()
            .ok_or(ViewportError::NoRenderTarget)?;
        let depth_view = self
            .depth_view
            .as_ref()
            .ok_or(ViewportError::NoRenderTarget)?;

        let mut encoder = self
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                label: Some("manikin_viewport_encoder"),
            });

        {
            let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("manikin_viewport_pass"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: color_view,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color {
                            r: clear_color[0] as f64,
                            g: clear_color[1] as f64,
                            b: clear_color[2] as f64,
                            a: clear_color[3] as f64,
                        }),
                        store: wgpu::StoreOp::Store,
                    },
                })],
                depth_stencil_attachment: Some(wgpu::RenderPassDepthStencilAttachment {
                    view: depth_view,
                    depth_ops: Some(wgpu::Operations {
                        load: wgpu::LoadOp::Clear(1.0),
                        store: wgpu::StoreOp::Store,
                    }),
                    stencil_ops: None,
                }),
                timestamp_writes: None,
                occlusion_query_set: None,
            });

            // 3a. Optional studio sky gradient backdrop
            if draw_sky {
                pass.set_pipeline(&self.sky_pipeline);
                pass.set_bind_group(0, &self.sky_bind_group, &[]);
                pass.draw(0..3, 0..1);
            }

            // 3b. Depth-tested background grid, 72" survivor cage, and skeleton lines
            if bg_line_count > 0 {
                if let Some(ref line_vb) = self.line_vb {
                    pass.set_pipeline(&self.line_pipeline_depth);
                    pass.set_bind_group(0, &self.line_bind_group, &[]);
                    pass.set_vertex_buffer(0, line_vb.slice(..));
                    pass.draw(0..bg_line_count, 0..1);
                }
            }

            // 3c. Character 3-pass meshes + optional wireframe + weapons/props
            for draw in &scheduled_draws {
                let Some(pipeline) = self.mesh_pipelines.get(&draw.pipeline_key) else {
                    continue;
                };
                let vb = match draw.source {
                    DrawVertexSource::Part(idx) => {
                        self.parts.get(idx).and_then(|p| p.vertex_buffer.as_ref())
                    }
                    DrawVertexSource::ViewmodelArms => self
                        .viewmodel_arms_part
                        .as_ref()
                        .and_then(|p| p.vertex_buffer.as_ref()),
                    DrawVertexSource::PropBuffer => self.prop_vb.as_ref(),
                };
                let Some(vb) = vb else {
                    continue;
                };
                let mat_bg = match draw.material_source {
                    DrawMaterialSource::Fallback => &self.fallback_material_bg,
                    DrawMaterialSource::Character(idx) => self
                        .materials
                        .get(&idx)
                        .map(|m| &m.bind_group)
                        .unwrap_or(&self.fallback_material_bg),
                    DrawMaterialSource::Weapon(idx) => self
                        .weapon_materials
                        .get(&idx)
                        .map(|m| &m.bind_group)
                        .unwrap_or(&self.fallback_material_bg),
                };

                pass.set_pipeline(pipeline);
                pass.set_bind_group(0, &self.mesh_uniform_bg, &[draw.uniform_offset]);
                pass.set_bind_group(1, mat_bg, &[]);
                pass.set_vertex_buffer(0, vb.slice(..));
                pass.draw(draw.start_vertex..draw.start_vertex + draw.vertex_count, 0..1);
            }

            // 3d. Foreground overlay lines (weapon_bone crosshair, $Attachment RGB axes, $JiggleBone cones)
            if fg_line_count > 0 {
                if let Some(ref line_vb) = self.line_vb {
                    pass.set_pipeline(&self.line_pipeline_overlay);
                    pass.set_bind_group(0, &self.line_bind_group, &[]);
                    pass.set_vertex_buffer(0, line_vb.slice(..));
                    pass.draw(bg_line_count..bg_line_count + fg_line_count, 0..1);
                }
            }
        }

        self.queue.submit(std::iter::once(encoder.finish()));
        Ok(())
    }

    fn push_mesh_uniform(&mut self, cb: &MeshConstantBuffer) -> u32 {
        let offset = self.uniform_staging.len() as u32;
        let bytes = bytes_of(cb);
        self.uniform_staging.extend_from_slice(bytes);
        let pad = self.mesh_uniform_stride - bytes.len();
        if pad > 0 {
            self.uniform_staging.resize(self.uniform_staging.len() + pad, 0);
        }
        offset
    }

    fn schedule_third_person_draws(
        &mut self,
        state: &ViewportRenderState,
        camera: &CameraMatrices,
        ignore_part_visibility: bool,
        is_portrait_capture: bool,
        out_draws: &mut Vec<ScheduledMeshDraw>,
        prop_vertices: &mut Vec<GpuMeshVertex>,
    ) {
        let material_flags: HashMap<i32, ResolvedMaterialFlags> = self
            .materials
            .iter()
            .map(|(&idx, slot)| (idx, slot.flags.clone()))
            .collect();

        let part_slices: Vec<(PartExportMode, &str, &[PreviewSubMesh], &[Vec3])> = self
            .parts
            .iter()
            .map(|p| {
                (
                    p.default_mode,
                    p.name.as_str(),
                    p.sub_meshes.as_slice(),
                    p.submesh_centroids.as_slice(),
                )
            })
            .collect();

        let draw_list = build_sorted_draw_list(
            &part_slices,
            &state.part_modes,
            &material_flags,
            state.enable_alpha_test_cutout,
            state.show_outline,
            camera.view_proj,
            camera.eye,
            ignore_part_visibility,
        );

        let wvp = camera.wgpu_view_proj();
        let identity = Mat4::IDENTITY.to_cols_array_2d();
        let outdoor_flag = if state.active_lighting == PreviewLightingMode::OutdoorSunlight {
            1.0
        } else {
            0.0
        };

        for item in &draw_list {
            if self
                .parts
                .get(item.part_index)
                .and_then(|p| p.vertex_buffer.as_ref())
                .is_none()
            {
                continue;
            }
            let (cb, cull_mode, blend_mode) =
                self.build_submesh_uniform(state, camera, wvp, identity, outdoor_flag, item);
            let offset = self.push_mesh_uniform(&cb);
            out_draws.push(ScheduledMeshDraw {
                source: DrawVertexSource::Part(item.part_index),
                start_vertex: item.start_vertex as u32,
                vertex_count: item.vertex_count as u32,
                material_source: DrawMaterialSource::Character(item.material_index),
                pipeline_key: MeshPipelineKey {
                    blend: blend_mode,
                    cull: cull_mode,
                    wireframe: false,
                },
                uniform_offset: offset,
            });

            if state.wireframe_overlay && !is_portrait_capture && self.supports_wireframe_polygon {
                let mut wire_cb = cb;
                wire_cb.extra_flags[2] = 1.0;
                let wire_offset = self.push_mesh_uniform(&wire_cb);
                out_draws.push(ScheduledMeshDraw {
                    source: DrawVertexSource::Part(item.part_index),
                    start_vertex: item.start_vertex as u32,
                    vertex_count: item.vertex_count as u32,
                    material_source: DrawMaterialSource::Character(item.material_index),
                    pipeline_key: MeshPipelineKey {
                        blend: MeshBlendMode::Alpha,
                        cull: cull_mode,
                        wireframe: true,
                    },
                    uniform_offset: wire_offset,
                });
            }
        }

        if !is_portrait_capture {
            if let Some(ref weapon) = state.active_weapon_mesh {
                let world = state
                    .active_evaluated_pose
                    .as_ref()
                    .and_then(|pose| pose.get_bone_world(&weapon.attachment_bone_name))
                    .unwrap_or(Mat4::IDENTITY);
                self.schedule_weapon_mesh(
                    weapon,
                    &state.active_weapon_sub_meshes,
                    !state.active_weapon_material_slots.is_empty(),
                    state.enable_alpha_test_cutout,
                    world,
                    camera,
                    state.active_weapon_tint,
                    outdoor_flag,
                    out_draws,
                    prop_vertices,
                );
            }

            if state.show_holstered_attachments {
                for att in &state.active_holstered_attachments {
                    if let Some(ref mesh) = att.mesh {
                        self.schedule_weapon_mesh(
                            mesh,
                            &[],
                            false,
                            state.enable_alpha_test_cutout,
                            att.world_matrix,
                            camera,
                            get_attachment_tint(att.slot),
                            outdoor_flag,
                            out_draws,
                            prop_vertices,
                        );
                    }
                }
            }
        }
    }

    fn schedule_first_person_draws(
        &mut self,
        state: &ViewportRenderState,
        camera: &CameraMatrices,
        out_draws: &mut Vec<ScheduledMeshDraw>,
        prop_vertices: &mut Vec<GpuMeshVertex>,
    ) {
        // Without a real evaluated L4D2 1P viewmodel, keep the 3D viewport completely empty
        // (dark studio backdrop only — never render floating v_arms or placeholder boxes).
        let Some(ref vm_eval) = state.active_viewmodel_preview else {
            return;
        };

        let outdoor_flag = if state.active_lighting == PreviewLightingMode::OutdoorSunlight {
            1.0
        } else {
            0.0
        };

        if state.generate_first_person_arms {
            if let Some(ref vm_part) = self.viewmodel_arms_part {
                if vm_part.vertex_buffer.is_some() {
                    let material_flags: HashMap<i32, ResolvedMaterialFlags> = self
                        .materials
                        .iter()
                        .map(|(&idx, slot)| (idx, slot.flags.clone()))
                        .collect();
                    let single = [(
                        vm_part.default_mode,
                        vm_part.name.as_str(),
                        vm_part.sub_meshes.as_slice(),
                        vm_part.submesh_centroids.as_slice(),
                    )];
                    let empty_overrides = BTreeMap::new();
                    let draw_list = build_sorted_draw_list(
                        &single,
                        &empty_overrides,
                        &material_flags,
                        state.enable_alpha_test_cutout,
                        state.show_outline,
                        camera.view_proj,
                        camera.eye,
                        true,
                    );

                    let wvp = camera.wgpu_view_proj();
                    let identity = Mat4::IDENTITY.to_cols_array_2d();
                    for item in &draw_list {
                        let (cb, cull_mode, blend_mode) = self.build_submesh_uniform(
                            state,
                            camera,
                            wvp,
                            identity,
                            outdoor_flag,
                            item,
                        );
                        let offset = self.push_mesh_uniform(&cb);
                        out_draws.push(ScheduledMeshDraw {
                            source: DrawVertexSource::ViewmodelArms,
                            start_vertex: item.start_vertex as u32,
                            vertex_count: item.vertex_count as u32,
                            material_source: DrawMaterialSource::Character(item.material_index),
                            pipeline_key: MeshPipelineKey {
                                blend: blend_mode,
                                cull: cull_mode,
                                wireframe: false,
                            },
                            uniform_offset: offset,
                        });
                    }
                }
            }
        }

        if let Some(ref weapon) = vm_eval.weapon_mesh {
            let sub_meshes = if !vm_eval.weapon_sub_meshes.is_empty() {
                vm_eval.weapon_sub_meshes.as_slice()
            } else {
                state.active_weapon_sub_meshes.as_slice()
            };
            let has_weapon_mats = !vm_eval.weapon_material_slots.is_empty()
                || !state.active_weapon_material_slots.is_empty();
            self.schedule_weapon_mesh(
                weapon,
                sub_meshes,
                has_weapon_mats,
                state.enable_alpha_test_cutout,
                vm_eval.weapon_world_transform,
                camera,
                state.active_weapon_tint,
                outdoor_flag,
                out_draws,
                prop_vertices,
            );
        }
    }

    fn build_submesh_uniform(
        &self,
        state: &ViewportRenderState,
        camera: &CameraMatrices,
        wvp: [[f32; 4]; 4],
        world: [[f32; 4]; 4],
        outdoor_flag: f32,
        item: &super::scene::DrawCallItem,
    ) -> (MeshConstantBuffer, MaterialCullMode, MeshBlendMode) {
        let mat_slot = self.materials.get(&item.material_index);
        let flags = mat_slot.map(|m| &m.flags);
        let base_color = flags.map(|f| f.base_color).unwrap_or(Vec4::ONE);
        let has_albedo = mat_slot.is_some_and(|m| m.has_albedo);
        let has_lightwarp = mat_slot.is_some_and(|m| m.has_lightwarp);
        let has_bump = mat_slot.is_some_and(|m| m.has_bump);
        let is_compiled = flags.is_some_and(|f| f.is_compiled_vmt);
        let is_self_illum = flags.is_some_and(|f| f.is_self_illum);
        let alpha_cutoff = flags.map(|f| f.alpha_cutoff).unwrap_or(0.5);
        let cull_mode = flags
            .map(ResolvedMaterialFlags::effective_cull_mode)
            .unwrap_or(MaterialCullMode::Off);
        let alpha_mode_param = match item.pass {
            MaterialRenderPass::Opaque => 0.0,
            MaterialRenderPass::AlphaTest => 1.0,
            MaterialRenderPass::Translucent => -1.0,
        };
        let blend_mode = match item.pass {
            MaterialRenderPass::Opaque | MaterialRenderPass::AlphaTest => MeshBlendMode::Opaque,
            MaterialRenderPass::Translucent => {
                if item.is_additive {
                    MeshBlendMode::Additive
                } else {
                    MeshBlendMode::Alpha
                }
            }
        };

        let cb = MeshConstantBuffer {
            world_view_proj: wvp,
            world,
            camera_pos: [camera.eye.x, camera.eye.y, camera.eye.z, 1.0],
            base_color: base_color.to_array(),
            params: [
                if has_albedo { 1.0 } else { 0.0 },
                alpha_mode_param,
                0.0,
                if state.enable_anime_lightwarp { 1.0 } else { 0.0 },
            ],
            light_params: [
                outdoor_flag,
                0.0,
                if state.unlit_self_illum { 1.0 } else { 0.0 },
                alpha_cutoff,
            ],
            material_flags: [
                if is_compiled { 1.0 } else { 0.0 },
                if has_lightwarp { 1.0 } else { 0.0 },
                if is_self_illum { 1.0 } else { 0.0 },
                if item.is_additive { 1.0 } else { 0.0 },
            ],
            extra_flags: [if has_bump { 1.0 } else { 0.0 }, 1.0, 0.0, 0.0],
        };

        (cb, cull_mode, blend_mode)
    }

    #[allow(clippy::too_many_arguments)]
    fn schedule_weapon_mesh(
        &mut self,
        weapon: &SourceWeaponMesh,
        sub_meshes: &[PreviewSubMesh],
        use_weapon_materials: bool,
        enable_alpha_test_cutout: bool,
        world: Mat4,
        camera: &CameraMatrices,
        tint: Vec4,
        outdoor_flag: f32,
        out_draws: &mut Vec<ScheduledMeshDraw>,
        prop_vertices: &mut Vec<GpuMeshVertex>,
    ) {
        if weapon.triangle_vertices.is_empty() {
            return;
        }
        let base_start_vertex = prop_vertices.len() as u32;
        prop_vertices.extend(weapon.triangle_vertices.iter().map(|v| GpuMeshVertex {
            position: v.position.to_array(),
            normal: v.normal.to_array(),
            uv: v.uv.to_array(),
        }));
        let total_verts = weapon.triangle_vertices.len();
        let wvp = (camera.view_proj * world).to_cols_array_2d();
        let world_cols = world.to_cols_array_2d();
        let camera_pos = [camera.eye.x, camera.eye.y, camera.eye.z, 1.0];

        // Legacy fallback when no sub-meshes are provided: render entire weapon as a single opaque draw.
        if sub_meshes.is_empty() {
            let cb = MeshConstantBuffer {
                world_view_proj: wvp,
                world: world_cols,
                camera_pos,
                base_color: tint.to_array(),
                params: [0.0, 0.0, 0.0, 0.0],
                light_params: [outdoor_flag, 1.0, 0.0, 0.5],
                material_flags: [0.0; 4],
                extra_flags: [0.0; 4],
            };
            let offset = self.push_mesh_uniform(&cb);
            out_draws.push(ScheduledMeshDraw {
                source: DrawVertexSource::PropBuffer,
                start_vertex: base_start_vertex,
                vertex_count: total_verts as u32,
                material_source: DrawMaterialSource::Fallback,
                pipeline_key: MeshPipelineKey {
                    blend: MeshBlendMode::Opaque,
                    cull: MaterialCullMode::Off,
                    wireframe: false,
                },
                uniform_offset: offset,
            });
            return;
        }

        // 3-pass scheduling for weapon sub-meshes: Opaque -> AlphaTest -> Translucent/Additive (far-to-near).
        struct WeaponSubDraw {
            pass_order: u8,
            view_depth: f32,
            start_vertex: u32,
            vertex_count: u32,
            material_source: DrawMaterialSource,
            pipeline_key: MeshPipelineKey,
            cb: MeshConstantBuffer,
        }

        let mut pending: Vec<WeaponSubDraw> = Vec::with_capacity(sub_meshes.len());
        for sm in sub_meshes {
            let start = sm.start_vertex.min(total_verts);
            let end = start.saturating_add(sm.vertex_count).min(total_verts);
            let count = end - start;
            if count == 0 {
                continue;
            }

            let mat_slot = if use_weapon_materials {
                self.weapon_materials.get(&sm.material_index)
            } else {
                None
            };

            let (pass, cull_mode, blend_mode, cb, mat_source) = if let Some(slot) = mat_slot {
                let flags = &slot.flags;
                let pass = if flags.is_translucent || flags.is_additive {
                    MaterialRenderPass::Translucent
                } else if flags.alpha_test && enable_alpha_test_cutout {
                    MaterialRenderPass::AlphaTest
                } else {
                    MaterialRenderPass::Opaque
                };
                let alpha_mode_param = match pass {
                    MaterialRenderPass::Opaque => 0.0,
                    MaterialRenderPass::AlphaTest => 1.0,
                    MaterialRenderPass::Translucent => -1.0,
                };
                let blend_mode = match pass {
                    MaterialRenderPass::Opaque | MaterialRenderPass::AlphaTest => {
                        MeshBlendMode::Opaque
                    }
                    MaterialRenderPass::Translucent => {
                        if flags.is_additive {
                            MeshBlendMode::Additive
                        } else {
                            MeshBlendMode::Alpha
                        }
                    }
                };
                let cb = MeshConstantBuffer {
                    world_view_proj: wvp,
                    world: world_cols,
                    camera_pos,
                    base_color: flags.base_color.to_array(),
                    params: [
                        if slot.has_albedo { 1.0 } else { 0.0 },
                        alpha_mode_param,
                        0.0,
                        0.0,
                    ],
                    light_params: [outdoor_flag, 1.0, 0.0, flags.alpha_cutoff],
                    material_flags: [
                        1.0,
                        if slot.has_lightwarp { 1.0 } else { 0.0 },
                        if flags.is_self_illum { 1.0 } else { 0.0 },
                        if flags.is_additive { 1.0 } else { 0.0 },
                    ],
                    extra_flags: [0.0; 4],
                };
                (
                    pass,
                    flags.cull_mode,
                    blend_mode,
                    cb,
                    DrawMaterialSource::Weapon(sm.material_index),
                )
            } else {
                let cb = MeshConstantBuffer {
                    world_view_proj: wvp,
                    world: world_cols,
                    camera_pos,
                    base_color: tint.to_array(),
                    params: [0.0, 0.0, 0.0, 0.0],
                    light_params: [outdoor_flag, 1.0, 0.0, 0.5],
                    material_flags: [0.0; 4],
                    extra_flags: [0.0; 4],
                };
                (
                    MaterialRenderPass::Opaque,
                    MaterialCullMode::Off,
                    MeshBlendMode::Opaque,
                    cb,
                    DrawMaterialSource::Fallback,
                )
            };

            let pass_order = match pass {
                MaterialRenderPass::Opaque => 0,
                MaterialRenderPass::AlphaTest => 1,
                MaterialRenderPass::Translucent => 2,
            };

            let view_depth = if pass == MaterialRenderPass::Translucent {
                let step = (count / 256).max(1);
                let mut sum = Vec3::ZERO;
                let mut sampled = 0usize;
                let mut i = start;
                while i < end {
                    sum += weapon.triangle_vertices[i].position;
                    sampled += 1;
                    i += step;
                }
                let local_centroid = if sampled > 0 {
                    sum / sampled as f32
                } else {
                    Vec3::ZERO
                };
                let world_centroid = world.transform_point3(local_centroid);
                world_centroid.distance_squared(camera.eye)
            } else {
                0.0
            };

            pending.push(WeaponSubDraw {
                pass_order,
                view_depth,
                start_vertex: base_start_vertex + start as u32,
                vertex_count: count as u32,
                material_source: mat_source,
                pipeline_key: MeshPipelineKey {
                    blend: blend_mode,
                    cull: cull_mode,
                    wireframe: false,
                },
                cb,
            });
        }

        pending.sort_by(|a, b| {
            a.pass_order
                .cmp(&b.pass_order)
                .then_with(|| b.view_depth.total_cmp(&a.view_depth))
        });

        for item in pending {
            let offset = self.push_mesh_uniform(&item.cb);
            out_draws.push(ScheduledMeshDraw {
                source: DrawVertexSource::PropBuffer,
                start_vertex: item.start_vertex,
                vertex_count: item.vertex_count,
                material_source: item.material_source,
                pipeline_key: item.pipeline_key,
                uniform_offset: offset,
            });
        }
    }

    fn sync_scene_gpu_resources(&mut self, state: &ViewportRenderState, force_bind_pose: bool) {
        // Sync weapon materials BEFORE the preview_data == None early return so standalone
        // weapon rendering works even without a loaded character model.
        self.sync_weapon_materials(state);

        let Some(ref preview) = state.preview_data else {
            self.materials.clear();
            self.parts.clear();
            self.viewmodel_arms_part = None;
            return;
        };

        if self.synced_material_revision != state.material_revision {
            self.upload_materials(preview);
            self.synced_material_revision = state.material_revision;
        }

        let geometry_dirty = self.synced_geometry_revision != state.geometry_revision;
        let pose_dirty = self.synced_pose_revision != state.pose_revision
            || self.synced_portrait_bind_pose_override != force_bind_pose;

        if geometry_dirty {
            self.rebuild_geometry_buffers(preview);
            self.synced_geometry_revision = state.geometry_revision;
        }

        if geometry_dirty || pose_dirty {
            self.update_deformed_and_skinned_buffers(state, preview, force_bind_pose);
            self.synced_pose_revision = state.pose_revision;
            self.synced_portrait_bind_pose_override = force_bind_pose;
        }
    }

    fn upload_materials(&mut self, preview: &AvatarPreviewData) {
        self.materials.clear();

        for mat in &preview.materials {
            let (albedo_view, decoded_for_probe) =
                upload_material_albedo(&self.device, &self.queue, mat);
            let lightwarp_view = upload_material_lightwarp(&self.device, &self.queue, mat);
            let flags = classify_preview_material(mat, decoded_for_probe.as_deref());

            let has_albedo = albedo_view.is_some();
            let has_lightwarp = lightwarp_view.is_some();
            let has_bump = false;

            let bind_group = create_material_bind_group(
                &self.device,
                &self.mesh_material_bgl,
                albedo_view.as_ref().unwrap_or(&self.white_albedo_view),
                lightwarp_view
                    .as_ref()
                    .unwrap_or(&self.anime_lightwarp_view),
                &self.flat_normal_view,
                &self.samp_linear_wrap,
                &self.samp_linear_clamp,
                &mat.name,
            );

            self.materials.insert(
                mat.index,
                GpuMaterialSlot {
                    flags,
                    has_albedo,
                    has_lightwarp,
                    has_bump,
                    bind_group,
                },
            );
        }
    }

    fn sync_weapon_materials(&mut self, state: &ViewportRenderState) {
        let slots = effective_weapon_material_slots(state);
        if slots.is_empty() {
            if !self.weapon_materials.is_empty() || self.synced_weapon_materials_fingerprint.is_some()
            {
                self.weapon_materials.clear();
                self.synced_weapon_materials_fingerprint = None;
            }
            return;
        }

        let fingerprint = compute_weapon_materials_fingerprint(slots);
        if self.synced_weapon_materials_fingerprint == Some(fingerprint) {
            return;
        }

        self.weapon_materials.clear();
        for slot in slots {
            let (albedo_view, used_fallback_solid_tex) =
                upload_weapon_material_albedo(&self.device, &self.queue, slot);
            let lightwarp_view = upload_weapon_material_lightwarp(&self.device, &self.queue, slot);
            let mut flags = classify_weapon_material_slot(slot);
            // When decoded_rgba is absent we uploaded a 1x1 solid RGBA texture containing
            // slot.base_color, so keep uniform base_color = Vec4::ONE to avoid double-multiplying.
            if used_fallback_solid_tex {
                flags.base_color = Vec4::ONE;
            }

            let has_albedo = true;
            let has_lightwarp = lightwarp_view.is_some();
            let has_bump = false;

            let bind_group = create_material_bind_group(
                &self.device,
                &self.mesh_material_bgl,
                &albedo_view,
                lightwarp_view
                    .as_ref()
                    .unwrap_or(&self.anime_lightwarp_view),
                &self.flat_normal_view,
                &self.samp_linear_wrap,
                &self.samp_linear_clamp,
                &slot.material_name,
            );

            self.weapon_materials.insert(
                slot.slot_index,
                GpuMaterialSlot {
                    flags,
                    has_albedo,
                    has_lightwarp,
                    has_bump,
                    bind_group,
                },
            );
        }
        self.synced_weapon_materials_fingerprint = Some(fingerprint);
    }

    fn rebuild_geometry_buffers(&mut self, preview: &AvatarPreviewData) {
        self.parts.clear();

        for part in &preview.parts {
            let gpu_verts: Vec<GpuMeshVertex> =
                part.vertices.iter().map(GpuMeshVertex::from).collect();
            let centroids = compute_submesh_centroids(&part.vertices, &part.sub_meshes);
            let (vb, cap) = if gpu_verts.is_empty() {
                (None, 0)
            } else {
                let buf = create_vertex_buffer(&self.device, &self.queue, &gpu_verts, &part.name);
                (Some(buf), gpu_verts.len())
            };

            self.parts.push(GpuPartBuffer {
                name: part.name.clone(),
                default_mode: part.export_mode,
                vertex_buffer: vb,
                vertex_capacity: cap,
                vertex_count: gpu_verts.len(),
                sub_meshes: part.sub_meshes.clone(),
                submesh_centroids: centroids,
            });
        }

        self.viewmodel_arms_part = if let Some(ref vm_part) = preview.viewmodel_arms_part {
            let gpu_verts: Vec<GpuMeshVertex> =
                vm_part.vertices.iter().map(GpuMeshVertex::from).collect();
            let centroids = compute_submesh_centroids(&vm_part.vertices, &vm_part.sub_meshes);
            let (vb, cap) = if gpu_verts.is_empty() {
                (None, 0)
            } else {
                let buf =
                    create_vertex_buffer(&self.device, &self.queue, &gpu_verts, "viewmodel_arms");
                (Some(buf), gpu_verts.len())
            };
            Some(GpuPartBuffer {
                name: vm_part.name.clone(),
                default_mode: vm_part.export_mode,
                vertex_buffer: vb,
                vertex_capacity: cap,
                vertex_count: gpu_verts.len(),
                sub_meshes: vm_part.sub_meshes.clone(),
                submesh_centroids: centroids,
            })
        } else {
            None
        };
    }

    fn update_deformed_and_skinned_buffers(
        &mut self,
        state: &ViewportRenderState,
        preview: &AvatarPreviewData,
        force_bind_pose: bool,
    ) {
        let Some(ref retargeted) = preview.retargeted_model else {
            return;
        };

        let active_pose = if force_bind_pose {
            None
        } else {
            state.active_evaluated_pose.as_ref()
        };
        let active_expr = if force_bind_pose {
            FacialExpressionPreset::None
        } else {
            state.active_expression
        };
        let custom_flex = if force_bind_pose {
            None
        } else {
            Some(&state.custom_flex_weights)
        };

        let mut retargeted_by_name: HashMap<&str, usize> =
            HashMap::with_capacity(retargeted.mesh_parts.len());
        for (idx, rp) in retargeted.mesh_parts.iter().enumerate() {
            retargeted_by_name.insert(rp.name.as_str(), idx);
        }

        for gpu_part in &mut self.parts {
            let Some(&rp_idx) = retargeted_by_name.get(gpu_part.name.as_str()) else {
                continue;
            };
            let rp = &retargeted.mesh_parts[rp_idx];
            if rp.vertices.is_empty() {
                continue;
            }
            let skinned = build_deformed_and_skinned_vertices(
                rp,
                active_pose,
                active_expr,
                state.expression_weight,
                custom_flex,
                preview.use_linear_blend_skinning,
            );
            gpu_part.submesh_centroids = compute_submesh_centroids(&skinned, &gpu_part.sub_meshes);
            let gpu_verts: Vec<GpuMeshVertex> = skinned.iter().map(GpuMeshVertex::from).collect();
            upload_mesh_vertices_into_slot(&self.device, &self.queue, gpu_part, &gpu_verts);
        }

        if let (Some(ref mut vm_gpu), Some(ref vm_retargeted), Some(ref vm_eval)) = (
            self.viewmodel_arms_part.as_mut(),
            retargeted.viewmodel_arms_mesh.as_ref(),
            state.active_viewmodel_preview.as_ref(),
        ) {
            if !vm_retargeted.vertices.is_empty() {
                let skinned = skin_viewmodel_arms_vertices(vm_retargeted, vm_eval);
                vm_gpu.submesh_centroids = compute_submesh_centroids(&skinned, &vm_gpu.sub_meshes);
                let gpu_verts: Vec<GpuMeshVertex> =
                    skinned.iter().map(GpuMeshVertex::from).collect();
                upload_mesh_vertices_into_slot(&self.device, &self.queue, vm_gpu, &gpu_verts);
            }
        }
    }

    fn upload_line_vertices(&mut self, data: &[LineVertex]) {
        if data.is_empty() {
            return;
        }
        let needed = data.len();
        if self.line_vb.is_none() || self.line_vb_capacity < needed {
            let cap = needed.max(2048).next_power_of_two();
            let buf = self.device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("manikin_line_vb"),
                size: (cap * std::mem::size_of::<LineVertex>()) as u64,
                usage: wgpu::BufferUsages::VERTEX | wgpu::BufferUsages::COPY_DST,
                mapped_at_creation: false,
            });
            self.line_vb = Some(buf);
            self.line_vb_capacity = cap;
        }
        if let Some(ref vb) = self.line_vb {
            self.queue.write_buffer(vb, 0, bytemuck::cast_slice(data));
        }
    }

    fn upload_prop_vertices(&mut self, data: &[GpuMeshVertex]) {
        if data.is_empty() {
            return;
        }
        let needed = data.len();
        if self.prop_vb.is_none() || self.prop_vb_capacity < needed {
            let cap = needed.max(1024).next_power_of_two();
            let buf = self.device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("manikin_prop_vb"),
                size: (cap * std::mem::size_of::<GpuMeshVertex>()) as u64,
                usage: wgpu::BufferUsages::VERTEX | wgpu::BufferUsages::COPY_DST,
                mapped_at_creation: false,
            });
            self.prop_vb = Some(buf);
            self.prop_vb_capacity = cap;
        }
        if let Some(ref vb) = self.prop_vb {
            self.queue.write_buffer(vb, 0, bytemuck::cast_slice(data));
        }
    }
}

/// Self-contained offscreen `wgpu` 3D viewport session for headless verification, automated VGUI
/// portrait rendering, and screenshot tests across macOS and Windows.
pub struct OffscreenWgpuSession {
    pub renderer: Viewport3DRenderer,
    pub scene: ViewportSceneSession,
}

impl OffscreenWgpuSession {
    /// Creates an offscreen `wgpu` session with automatic Hardware -> WARP fallback.
    pub fn new() -> Result<Self, ViewportError> {
        Ok(Self {
            renderer: Viewport3DRenderer::create_headless()?,
            scene: ViewportSceneSession::new(),
        })
    }

    /// Renders the current scene at `(width, height)`.
    pub fn render(&mut self, width: u32, height: u32) -> Result<(), ViewportError> {
        self.renderer.render_viewport(&mut self.scene, width, height)
    }

    /// Renders and returns the captured straight `RGBA8888` image.
    pub fn render_and_capture(&mut self, width: u32, height: u32) -> Result<RgbaImage, ViewportError> {
        self.render(width, height)?;
        self.renderer.capture_rgba8()
    }

    /// Renders and saves a lossless PNG screenshot directly to `path`.
    pub fn render_and_save_png(
        &mut self,
        width: u32,
        height: u32,
        path: impl AsRef<Path>,
    ) -> Result<(), ViewportError> {
        self.render(width, height)?;
        self.renderer.save_png(path)
    }

    /// Captures a transparent-background VGUI portrait PNG (typically `512x512`).
    pub fn render_vgui_portrait_png(
        &mut self,
        request: &Portrait3DCaptureRequest,
        size: u32,
    ) -> Result<Vec<u8>, ViewportError> {
        self.renderer
            .render_vgui_portrait_png(&self.scene.state, request, size)
    }
}

/// Reads back any `Rgba8Unorm` / `Rgba8UnormSrgb` `COPY_SRC` texture into a tight `RgbaImage`.
pub fn readback_rgba8_texture(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    texture: &wgpu::Texture,
    width: u32,
    height: u32,
) -> Result<RgbaImage, ViewportError> {
    if width == 0 || height == 0 {
        return Err(ViewportError::NoRenderTarget);
    }
    let unpadded_bytes_per_row = (width as usize) * 4;
    let align = wgpu::COPY_BYTES_PER_ROW_ALIGNMENT as usize;
    let padded_bytes_per_row = align_up(unpadded_bytes_per_row, align);
    let buffer_size = (padded_bytes_per_row * (height as usize)) as u64;

    let staging = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("manikin_readback_staging"),
        size: buffer_size,
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });

    let mut encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
        label: Some("manikin_readback_encoder"),
    });
    encoder.copy_texture_to_buffer(
        wgpu::ImageCopyTexture {
            texture,
            mip_level: 0,
            origin: wgpu::Origin3d::ZERO,
            aspect: wgpu::TextureAspect::All,
        },
        wgpu::ImageCopyBuffer {
            buffer: &staging,
            layout: wgpu::ImageDataLayout {
                offset: 0,
                bytes_per_row: Some(padded_bytes_per_row as u32),
                rows_per_image: Some(height),
            },
        },
        wgpu::Extent3d {
            width,
            height,
            depth_or_array_layers: 1,
        },
    );
    queue.submit(std::iter::once(encoder.finish()));

    let slice = staging.slice(..);
    let map_result: Arc<Mutex<Option<Result<(), wgpu::BufferAsyncError>>>> =
        Arc::new(Mutex::new(None));
    let map_result_cb = Arc::clone(&map_result);
    slice.map_async(wgpu::MapMode::Read, move |res| {
        if let Ok(mut guard) = map_result_cb.lock() {
            *guard = Some(res);
        }
    });
    device.poll(wgpu::Maintain::Wait);

    let mapped_status = map_result
        .lock()
        .ok()
        .and_then(|mut g| g.take())
        .ok_or_else(|| ViewportError::Resource("GPU readback map_async did not complete".to_owned()))?;
    mapped_status
        .map_err(|e| ViewportError::Resource(format!("GPU readback map_async failed: {e}")))?;

    let view = slice.get_mapped_range();
    let mut pixels = vec![0u8; unpadded_bytes_per_row * (height as usize)];
    for y in 0..height as usize {
        let src_start = y * padded_bytes_per_row;
        let dst_start = y * unpadded_bytes_per_row;
        pixels[dst_start..dst_start + unpadded_bytes_per_row]
            .copy_from_slice(&view[src_start..src_start + unpadded_bytes_per_row]);
    }
    drop(view);
    staging.unmap();

    RgbaImage::from_raw(width, height, pixels)
        .ok_or_else(|| ViewportError::Image("Failed to build RgbaImage from readback".to_owned()))
}

// ---------------------------------------------------------------------------
// Internal wgpu resource helpers
// ---------------------------------------------------------------------------

#[inline]
fn align_up(value: usize, align: usize) -> usize {
    if align == 0 {
        return value;
    }
    (value + align - 1) & !(align - 1)
}

fn straight_alpha_blend() -> wgpu::BlendState {
    wgpu::BlendState {
        color: wgpu::BlendComponent {
            src_factor: wgpu::BlendFactor::SrcAlpha,
            dst_factor: wgpu::BlendFactor::OneMinusSrcAlpha,
            operation: wgpu::BlendOperation::Add,
        },
        alpha: wgpu::BlendComponent {
            src_factor: wgpu::BlendFactor::One,
            dst_factor: wgpu::BlendFactor::OneMinusSrcAlpha,
            operation: wgpu::BlendOperation::Add,
        },
    }
}

fn additive_blend() -> wgpu::BlendState {
    wgpu::BlendState {
        color: wgpu::BlendComponent {
            src_factor: wgpu::BlendFactor::SrcAlpha,
            dst_factor: wgpu::BlendFactor::One,
            operation: wgpu::BlendOperation::Add,
        },
        alpha: wgpu::BlendComponent {
            src_factor: wgpu::BlendFactor::Zero,
            dst_factor: wgpu::BlendFactor::One,
            operation: wgpu::BlendOperation::Add,
        },
    }
}

fn create_mesh_pipeline(
    device: &wgpu::Device,
    layout: &wgpu::PipelineLayout,
    shader: &wgpu::ShaderModule,
    vb_layout: &wgpu::VertexBufferLayout<'_>,
    key: MeshPipelineKey,
) -> wgpu::RenderPipeline {
    let blend = match key.blend {
        MeshBlendMode::Opaque => Some(wgpu::BlendState::REPLACE),
        MeshBlendMode::Alpha => Some(straight_alpha_blend()),
        MeshBlendMode::Additive => Some(additive_blend()),
    };
    let cull_mode = match key.cull {
        MaterialCullMode::Off => None,
        MaterialCullMode::Back => Some(wgpu::Face::Back),
        MaterialCullMode::Front => Some(wgpu::Face::Front),
    };
    let depth_write_enabled = key.blend == MeshBlendMode::Opaque && !key.wireframe;
    let bias = if key.wireframe {
        wgpu::DepthBiasState {
            constant: -2,
            slope_scale: -1.0,
            clamp: 0.0,
        }
    } else {
        wgpu::DepthBiasState::default()
    };

    device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: Some("manikin_mesh_pipeline"),
        layout: Some(layout),
        vertex: wgpu::VertexState {
            module: shader,
            entry_point: "vs_main",
            compilation_options: Default::default(),
            buffers: std::slice::from_ref(vb_layout),
        },
        fragment: Some(wgpu::FragmentState {
            module: shader,
            entry_point: "fs_main",
            compilation_options: Default::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format: wgpu::TextureFormat::Rgba8Unorm,
                blend,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        primitive: wgpu::PrimitiveState {
            topology: wgpu::PrimitiveTopology::TriangleList,
            front_face: wgpu::FrontFace::Ccw,
            cull_mode,
            polygon_mode: if key.wireframe {
                wgpu::PolygonMode::Line
            } else {
                wgpu::PolygonMode::Fill
            },
            ..Default::default()
        },
        depth_stencil: Some(wgpu::DepthStencilState {
            format: wgpu::TextureFormat::Depth24Plus,
            depth_write_enabled,
            depth_compare: wgpu::CompareFunction::LessEqual,
            stencil: wgpu::StencilState::default(),
            bias,
        }),
        multisample: wgpu::MultisampleState::default(),
        multiview: None,
        cache: None,
    })
}

fn create_dynamic_mesh_uniform_buffer(
    device: &wgpu::Device,
    bgl: &wgpu::BindGroupLayout,
    stride: usize,
    slot_capacity: usize,
) -> (wgpu::Buffer, wgpu::BindGroup) {
    let buffer = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("manikin_mesh_dynamic_ub"),
        size: (stride * slot_capacity.max(1)) as u64,
        usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let bind_group = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: Some("manikin_mesh_dynamic_ub_bg"),
        layout: bgl,
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: wgpu::BindingResource::Buffer(wgpu::BufferBinding {
                buffer: &buffer,
                offset: 0,
                size: wgpu::BufferSize::new(std::mem::size_of::<MeshConstantBuffer>() as u64),
            }),
        }],
    });
    (buffer, bind_group)
}

#[allow(clippy::too_many_arguments)]
fn create_material_bind_group(
    device: &wgpu::Device,
    bgl: &wgpu::BindGroupLayout,
    albedo_view: &wgpu::TextureView,
    lightwarp_view: &wgpu::TextureView,
    bump_view: &wgpu::TextureView,
    linear_samp: &wgpu::Sampler,
    clamp_samp: &wgpu::Sampler,
    label: &str,
) -> wgpu::BindGroup {
    device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: Some(label),
        layout: bgl,
        entries: &[
            wgpu::BindGroupEntry {
                binding: 0,
                resource: wgpu::BindingResource::TextureView(albedo_view),
            },
            wgpu::BindGroupEntry {
                binding: 1,
                resource: wgpu::BindingResource::TextureView(lightwarp_view),
            },
            wgpu::BindGroupEntry {
                binding: 2,
                resource: wgpu::BindingResource::TextureView(bump_view),
            },
            wgpu::BindGroupEntry {
                binding: 3,
                resource: wgpu::BindingResource::Sampler(linear_samp),
            },
            wgpu::BindGroupEntry {
                binding: 4,
                resource: wgpu::BindingResource::Sampler(clamp_samp),
            },
        ],
    })
}

fn create_rgba8_texture_view(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    width: u32,
    height: u32,
    rgba: &[u8],
    label: &str,
) -> wgpu::TextureView {
    let w = width.max(1);
    let h = height.max(1);
    let tex = device.create_texture(&wgpu::TextureDescriptor {
        label: Some(label),
        size: wgpu::Extent3d {
            width: w,
            height: h,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::COPY_DST,
        view_formats: &[],
    });
    let expected = (w as usize) * (h as usize) * 4;
    if rgba.len() >= expected {
        queue.write_texture(
            wgpu::ImageCopyTexture {
                texture: &tex,
                mip_level: 0,
                origin: wgpu::Origin3d::ZERO,
                aspect: wgpu::TextureAspect::All,
            },
            &rgba[..expected],
            wgpu::ImageDataLayout {
                offset: 0,
                bytes_per_row: Some(w * 4),
                rows_per_image: Some(h),
            },
            wgpu::Extent3d {
                width: w,
                height: h,
                depth_or_array_layers: 1,
            },
        );
    }
    tex.create_view(&wgpu::TextureViewDescriptor::default())
}

fn upload_material_albedo(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    mat: &PreviewMaterial,
) -> (Option<wgpu::TextureView>, Option<Vec<u8>>) {
    if let Some(ref rgba) = mat.decoded_rgba_bytes {
        let w = mat.texture_width as u32;
        let h = mat.texture_height as u32;
        if w > 0 && h > 0 && rgba.len() >= (w as usize) * (h as usize) * 4 {
            let view = create_rgba8_texture_view(device, queue, w, h, rgba, &mat.name);
            return (Some(view), Some(rgba.clone()));
        }
    }

    if let Some(ref encoded) = mat.encoded_texture_bytes {
        if let Ok(img) = decode_png_to_rgba(encoded) {
            let (tw, th) = (img.width(), img.height());
            let raw = img.into_raw();
            if tw > 0 && th > 0 {
                let view = create_rgba8_texture_view(device, queue, tw, th, &raw, &mat.name);
                return (Some(view), Some(raw));
            }
        }
    }

    (None, None)
}

fn upload_material_lightwarp(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    mat: &PreviewMaterial,
) -> Option<wgpu::TextureView> {
    if let Some(ref rgba) = mat.lightwarp_rgba_bytes {
        let w = mat.lightwarp_width as u32;
        let h = mat.lightwarp_height as u32;
        if w > 0 && h > 0 && rgba.len() >= (w as usize) * (h as usize) * 4 {
            return Some(create_rgba8_texture_view(
                device,
                queue,
                w,
                h,
                rgba,
                "material_lightwarp",
            ));
        }
    }
    None
}

fn effective_weapon_material_slots(state: &ViewportRenderState) -> &[WeaponMaterialSlot] {
    if state.is_first_person_camera() {
        if let Some(ref vm_eval) = state.active_viewmodel_preview {
            if !vm_eval.weapon_material_slots.is_empty() {
                return vm_eval.weapon_material_slots.as_slice();
            }
        }
    }
    state.active_weapon_material_slots.as_slice()
}

fn fnv1a_update(mut hash: u64, bytes: &[u8]) -> u64 {
    const FNV_PRIME: u64 = 0x100000001b3;
    for &b in bytes {
        hash ^= b as u64;
        hash = hash.wrapping_mul(FNV_PRIME);
    }
    hash
}

fn fnv1a_hash_pixel_buffer(mut hash: u64, data: &[u8]) -> u64 {
    hash = fnv1a_update(hash, &(data.len() as u64).to_le_bytes());
    if data.len() <= 65_536 {
        return fnv1a_update(hash, data);
    }
    hash = fnv1a_update(hash, &data[..256]);
    hash = fnv1a_update(hash, &data[data.len() - 256..]);
    let step = (data.len() / 256).max(1);
    let mut idx = 0usize;
    while idx < data.len() {
        let end = (idx + 4).min(data.len());
        hash = fnv1a_update(hash, &data[idx..end]);
        idx += step;
    }
    hash
}

fn compute_weapon_materials_fingerprint(slots: &[WeaponMaterialSlot]) -> u64 {
    let mut h: u64 = 0xcbf29ce484222325;
    h = fnv1a_update(h, &(slots.len() as u64).to_le_bytes());
    for slot in slots {
        h = fnv1a_update(h, &slot.slot_index.to_le_bytes());
        h = fnv1a_update(h, slot.material_name.as_bytes());
        if let Some(ref p) = slot.vmt_path {
            h = fnv1a_update(h, p.as_bytes());
        }
        if let Some(ref p) = slot.base_texture_path {
            h = fnv1a_update(h, p.as_bytes());
        }
        if let Some(ref p) = slot.lightwarp_path {
            h = fnv1a_update(h, p.as_bytes());
        }
        let bool_bits: u8 = (slot.alpha_test as u8)
            | ((slot.translucent as u8) << 1)
            | ((slot.no_cull as u8) << 2)
            | ((slot.additive as u8) << 3)
            | ((slot.self_illum as u8) << 4)
            | ((slot.decoded_rgba.is_some() as u8) << 5)
            | ((slot.lightwarp_rgba.is_some() as u8) << 6);
        let cull_tag: u8 = match slot.cull_mode {
            MaterialCullMode::Off => 0,
            MaterialCullMode::Front => 1,
            MaterialCullMode::Back => 2,
        };
        let alpha_tag: u8 = match slot.alpha_mode {
            MaterialAlphaMode::Opaque => 0,
            MaterialAlphaMode::Cutout => 1,
            MaterialAlphaMode::Translucent => 2,
        };
        h = fnv1a_update(h, &[bool_bits, cull_tag, alpha_tag]);
        h = fnv1a_update(h, &slot.alpha_test_reference.to_bits().to_le_bytes());
        for c in slot.base_color.to_array() {
            h = fnv1a_update(h, &c.to_bits().to_le_bytes());
        }
        h = fnv1a_update(h, &(slot.texture_width as u64).to_le_bytes());
        h = fnv1a_update(h, &(slot.texture_height as u64).to_le_bytes());
        if let Some(ref rgba) = slot.decoded_rgba {
            h = fnv1a_hash_pixel_buffer(h, rgba);
        }
        h = fnv1a_update(h, &(slot.lightwarp_width as u64).to_le_bytes());
        h = fnv1a_update(h, &(slot.lightwarp_height as u64).to_le_bytes());
        if let Some(ref lw) = slot.lightwarp_rgba {
            h = fnv1a_hash_pixel_buffer(h, lw);
        }
    }
    h
}

fn classify_weapon_material_slot(slot: &WeaponMaterialSlot) -> ResolvedMaterialFlags {
    let is_translucent = slot.translucent
        || slot.additive
        || slot.alpha_mode == MaterialAlphaMode::Translucent
        || slot.base_color.w < 0.98;
    let alpha_test =
        !is_translucent && (slot.alpha_test || slot.alpha_mode == MaterialAlphaMode::Cutout);
    let alpha_cutoff = if slot.alpha_test_reference > 0.0005 {
        slot.alpha_test_reference.clamp(0.005, 0.98)
    } else {
        0.5
    };
    let cull_mode = if slot.no_cull {
        MaterialCullMode::Off
    } else if slot.cull_mode == MaterialCullMode::Front {
        MaterialCullMode::Front
    } else {
        MaterialCullMode::Back
    };
    let is_self_illum = slot.self_illum
        || slot
            .source_vmt
            .as_ref()
            .is_some_and(|v| v.self_illum || v.shader.eq_ignore_ascii_case("UnlitGeneric"));

    ResolvedMaterialFlags {
        name: slot.material_name.clone(),
        base_color: slot.base_color,
        alpha_test,
        alpha_mode: slot.alpha_mode,
        alpha_cutoff,
        render_queue: if is_translucent {
            3000
        } else if alpha_test {
            2450
        } else {
            2000
        },
        cull_mode,
        is_translucent,
        is_additive: slot.additive,
        is_self_illum,
        has_explicit_unity_material: false,
        is_compiled_vmt: true,
        is_outline: false,
    }
}

fn upload_weapon_material_albedo(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    slot: &WeaponMaterialSlot,
) -> (wgpu::TextureView, bool) {
    if let Some(ref rgba) = slot.decoded_rgba {
        let w = slot.texture_width as u32;
        let h = slot.texture_height as u32;
        if w > 0 && h > 0 && rgba.len() >= (w as usize) * (h as usize) * 4 {
            let view = create_rgba8_texture_view(device, queue, w, h, rgba, &slot.material_name);
            return (view, false);
        }
    }
    let px = [
        (slot.base_color.x.clamp(0.0, 1.0) * 255.0).round() as u8,
        (slot.base_color.y.clamp(0.0, 1.0) * 255.0).round() as u8,
        (slot.base_color.z.clamp(0.0, 1.0) * 255.0).round() as u8,
        (slot.base_color.w.clamp(0.0, 1.0) * 255.0).round() as u8,
    ];
    let view = create_rgba8_texture_view(device, queue, 1, 1, &px, &slot.material_name);
    (view, true)
}

fn upload_weapon_material_lightwarp(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    slot: &WeaponMaterialSlot,
) -> Option<wgpu::TextureView> {
    if let Some(ref rgba) = slot.lightwarp_rgba {
        let w = slot.lightwarp_width as u32;
        let h = slot.lightwarp_height as u32;
        if w > 0 && h > 0 && rgba.len() >= (w as usize) * (h as usize) * 4 {
            return Some(create_rgba8_texture_view(
                device,
                queue,
                w,
                h,
                rgba,
                "weapon_lightwarp",
            ));
        }
    }
    None
}

fn create_vertex_buffer(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    verts: &[GpuMeshVertex],
    label: &str,
) -> wgpu::Buffer {
    let byte_len = (verts.len().max(1) * std::mem::size_of::<GpuMeshVertex>()) as u64;
    let buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some(label),
        size: byte_len,
        usage: wgpu::BufferUsages::VERTEX | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    if !verts.is_empty() {
        queue.write_buffer(&buf, 0, bytemuck::cast_slice(verts));
    }
    buf
}

fn upload_mesh_vertices_into_slot(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    slot: &mut GpuPartBuffer,
    verts: &[GpuMeshVertex],
) {
    if verts.is_empty() {
        slot.vertex_count = 0;
        return;
    }
    if slot.vertex_buffer.is_none() || slot.vertex_capacity < verts.len() {
        let buf = create_vertex_buffer(device, queue, verts, &slot.name);
        slot.vertex_buffer = Some(buf);
        slot.vertex_capacity = verts.len();
        slot.vertex_count = verts.len();
    } else if let Some(ref vb) = slot.vertex_buffer {
        queue.write_buffer(vb, 0, bytemuck::cast_slice(verts));
        slot.vertex_count = verts.len();
    }
}
