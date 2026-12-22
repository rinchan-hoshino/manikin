//! Pure-Rust RGBA8 / BGRA8 PNG encoder & decoder replacing `WicPngCodec.cs`.
//!
//! Backed by the workspace `image` crate with zero COM/WIC dependencies so PNG capture,
//! portrait conversion, and texture decoding work identically on Windows and macOS tests.

use std::io::Cursor;
use std::path::Path;

use image::codecs::png::PngEncoder;
use image::{ColorType, ImageEncoder, RgbaImage};

use super::ViewportError;

/// Converts a top-down BGRA8888 (or RGBA8888) row-pitched GPU staging buffer into an [`RgbaImage`].
///
/// Mirrors `WicPngCodec.CreateBitmapSourceFromTexture` channel swizzling while always returning
/// straight `RGBA8888` pixel order suitable for `image` crate PNG writing and `egui::ColorImage`.
pub fn bgra_to_rgba_image(
    src_bytes: &[u8],
    width: u32,
    height: u32,
    row_pitch: usize,
    is_bgra: bool,
) -> Result<RgbaImage, ViewportError> {
    let w = width as usize;
    let h = height as usize;
    if w == 0 || h == 0 {
        return Err(ViewportError::Image(
            "Cannot convert zero-sized image buffer".to_owned(),
        ));
    }
    let dst_stride = w * 4;
    if row_pitch < dst_stride {
        return Err(ViewportError::Image(format!(
            "Row pitch {row_pitch} is smaller than width*4 ({dst_stride})"
        )));
    }
    let min_required = row_pitch.saturating_mul(h.saturating_sub(1)) + dst_stride;
    if src_bytes.len() < min_required {
        return Err(ViewportError::Image(format!(
            "Source buffer too small: {} bytes < required {min_required} bytes",
            src_bytes.len()
        )));
    }

    let mut rgba = vec![0u8; dst_stride * h];
    for y in 0..h {
        let src_row = &src_bytes[y * row_pitch..y * row_pitch + dst_stride];
        let dst_row = &mut rgba[y * dst_stride..(y + 1) * dst_stride];
        if is_bgra {
            for x in 0..w {
                let i = x * 4;
                dst_row[i] = src_row[i + 2];
                dst_row[i + 1] = src_row[i + 1];
                dst_row[i + 2] = src_row[i];
                dst_row[i + 3] = src_row[i + 3];
            }
        } else {
            dst_row.copy_from_slice(src_row);
        }
    }

    RgbaImage::from_raw(width, height, rgba)
        .ok_or_else(|| ViewportError::Image("Failed to construct RgbaImage from pixel buffer".to_owned()))
}

/// Encodes an [`RgbaImage`] into lossless PNG bytes.
pub fn rgba_image_to_png_bytes(image: &RgbaImage) -> Result<Vec<u8>, ViewportError> {
    rgba_to_png_bytes(image.as_raw(), image.width(), image.height())
}

/// Encodes a tight `RGBA8888` byte buffer into lossless PNG bytes.
pub fn rgba_to_png_bytes(rgba: &[u8], width: u32, height: u32) -> Result<Vec<u8>, ViewportError> {
    let expected = (width as usize)
        .checked_mul(height as usize)
        .and_then(|px| px.checked_mul(4))
        .ok_or_else(|| ViewportError::Image("Image dimensions overflow".to_owned()))?;
    if width == 0 || height == 0 || rgba.len() < expected {
        return Err(ViewportError::Image(format!(
            "Invalid RGBA buffer ({} bytes) for {width}x{height}",
            rgba.len()
        )));
    }

    let mut out = Vec::with_capacity((expected / 4).max(1024));
    let encoder = PngEncoder::new(Cursor::new(&mut out));
    encoder
        .write_image(&rgba[..expected], width, height, ColorType::Rgba8.into())
        .map_err(|e| ViewportError::Image(format!("PNG encode failed: {e}")))?;
    Ok(out)
}

/// Saves an [`RgbaImage`] to `path` as a lossless PNG file (creating parent directories if needed).
pub fn save_rgba_png(image: &RgbaImage, path: impl AsRef<Path>) -> Result<(), ViewportError> {
    let path = path.as_ref();
    if let Some(parent) = path.parent() {
        if !parent.as_os_str().is_empty() {
            std::fs::create_dir_all(parent)?;
        }
    }
    let png_bytes = rgba_image_to_png_bytes(image)?;
    std::fs::write(path, png_bytes)?;
    Ok(())
}

/// Decodes PNG (or any `image`-supported) bytes into an [`RgbaImage`].
pub fn decode_png_to_rgba(png_bytes: &[u8]) -> Result<RgbaImage, ViewportError> {
    if png_bytes.is_empty() {
        return Err(ViewportError::Image("Empty PNG payload".to_owned()));
    }
    let img = image::load_from_memory(png_bytes)
        .map_err(|e| ViewportError::Image(format!("Image decode failed: {e}")))?;
    Ok(img.to_rgba8())
}

/// Reads any supported local image file (`.png`, `.jpg`, `.jpeg`, `.webp`, `.bmp`, `.tga`) and
/// returns normalized RGBA8 PNG bytes consumable by `manikin_core::formats::VtfWriter` and
/// `VguiPortraitComposer` (1:1 replacement for `WicPngCodec.ConvertImageFileToPngBytes`).
pub fn convert_image_file_to_png_bytes(file_path: impl AsRef<Path>) -> Result<Vec<u8>, ViewportError> {
    let path = file_path.as_ref();
    if !path.is_file() {
        return Err(ViewportError::Image(format!(
            "Image file does not exist: {}",
            path.display()
        )));
    }
    let bytes = std::fs::read(path)?;
    let rgba = match image::load_from_memory(&bytes) {
        Ok(img) => img.to_rgba8(),
        Err(primary_err) => {
            if let Ok(fmt) = image::ImageFormat::from_path(path) {
                image::load_from_memory_with_format(&bytes, fmt)
                    .map_err(|e| ViewportError::Image(format!("Image decode failed: {e}")))?
                    .to_rgba8()
            } else {
                return Err(ViewportError::Image(format!(
                    "Image decode failed: {primary_err}"
                )));
            }
        }
    };
    rgba_image_to_png_bytes(&rgba)
}
