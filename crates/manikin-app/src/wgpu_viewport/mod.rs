//! Cross-platform `wgpu` 3D Anime Viewport & Offscreen Capture Engine for Manikin.
//!
//! Works identically across macOS (Metal) and Windows (DX12 Hardware -> WARP software fallback):
//! - [`camera`]: 3P orbit / pan / dolly camera, 1P `51°` L4D2 viewmodel camera, and deterministic
//!   VGUI portrait photography cameras.
//! - [`scene`]: 16-byte aligned WGSL uniform buffers & shaders (`sky.wgsl`, `mesh.wgsl`, `line.wgsl`),
//!   CPU skinning / VTA flex deformation, 3-pass material sorting (`Opaque` -> `$alphatest` ->
//!   `$translucent`), 72" L4D2 survivor cage / skeleton / `$Attachment` / `$JiggleBone` cone
//!   line builders, and procedural `lightwarp_anime` 1D LUT.
//! - [`png_codec`]: Pure-Rust `RGBA8` / `BGRA8` PNG encoder & decoder (`image` crate).
//! - [`renderer`]: Cross-platform `wgpu` 3D viewport renderer writing to an offscreen `Rgba8Unorm`
//!   color target (with a zero-copy `Rgba8UnormSrgb` view for `egui_wgpu::Renderer::register_native_texture`)
//!   + `Depth24Plus` depth buffer, `capture_rgba8()`, `render_vgui_portrait_png()`, and
//!   [`OffscreenWgpuSession`] for headless rendering.

pub mod camera;
pub mod png_codec;
pub mod renderer;
pub mod scene;

use thiserror::Error;

/// Unified error type for the Manikin `wgpu` 3D viewport engine and PNG codec.
#[derive(Debug, Error)]
pub enum ViewportError {
    #[error("wgpu adapter/device initialization failed: {0}")]
    DeviceCreation(String),

    #[error("wgpu resource error: {0}")]
    Resource(String),

    #[error("Render target is not initialized or has invalid dimensions")]
    NoRenderTarget,

    #[error("Image / PNG codec error: {0}")]
    Image(String),

    #[error("I/O error: {0}")]
    Io(#[from] std::io::Error),
}

pub use camera::{
    CameraMatrices, CameraPreset, OrbitCamera, DEFAULT_3P_FOV_DEG, L4D2_1P_VIEWMODEL_FOV_DEG,
};
pub use png_codec::{
    bgra_to_rgba_image, convert_image_file_to_png_bytes, decode_png_to_rgba, rgba_image_to_png_bytes,
    rgba_to_png_bytes, save_rgba_png,
};
pub use renderer::{
    block_on_wgpu, create_headless_wgpu_device, OffscreenWgpuSession, Viewport3DRenderer,
};
pub use scene::{
    build_deformed_and_skinned_vertices, build_floor_and_reference_lines,
    build_foreground_guide_lines, build_sorted_draw_list, classify_preview_material,
    compute_submesh_centroids, detect_alpha_cutout, generate_anime_lightwarp_lut_rgba,
    skin_viewmodel_arms_vertices, DrawCallItem, GpuMeshVertex, LineConstantBuffer, LineVertex,
    MaterialRenderPass, MeshConstantBuffer, Portrait3DCaptureRequest, PreviewLightingMode,
    ResolvedMaterialFlags, SkyConstantBuffer, ViewportRenderState, ViewportSceneSession,
    LINE_SHADER_WGSL, MESH_SHADER_WGSL, SKY_GRADIENT_SHADER_WGSL,
};
