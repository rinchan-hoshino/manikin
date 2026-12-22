//! Pure Rust Valve Texture Format (VTF v7.0–v7.5) binary decoder.
//!
//! Decodes the highest-resolution mipmap (mip 0, frame 0, face 0) directly to straight
//! `RGBA8888`, faithfully preserving DXT1/DXT3/DXT5 block compression and alpha channels.

use std::fs;
use std::path::Path;

use super::SourceEngineError;

/// Valve Texture Format (VTF) image format codes matching Valve SDK `ImageFormat` enum.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[repr(i32)]
pub enum SourceVtfFormat {
    None = -1,
    Rgba8888 = 0,
    Abgr8888 = 1,
    Rgb888 = 2,
    Bgr888 = 3,
    Rgb565 = 4,
    I8 = 5,
    Ia88 = 6,
    P8 = 7,
    A8 = 8,
    Rgb888BlueScreen = 9,
    Bgr888BlueScreen = 10,
    Argb8888 = 11,
    Bgra8888 = 12,
    Dxt1 = 13,
    Dxt3 = 14,
    Dxt5 = 15,
    Bgrx8888 = 16,
    Bgra4444 = 19,
    Dxt1OneBitAlpha = 20,
    Bgra5551 = 21,
    Uv88 = 22,
}

impl SourceVtfFormat {
    /// Converts a raw Valve SDK `i32` format code into a `SourceVtfFormat`.
    pub fn from_raw(code: i32) -> Result<Self, SourceEngineError> {
        match code {
            -1 => Ok(Self::None),
            0 => Ok(Self::Rgba8888),
            1 => Ok(Self::Abgr8888),
            2 => Ok(Self::Rgb888),
            3 => Ok(Self::Bgr888),
            4 => Ok(Self::Rgb565),
            5 => Ok(Self::I8),
            6 => Ok(Self::Ia88),
            7 => Ok(Self::P8),
            8 => Ok(Self::A8),
            9 => Ok(Self::Rgb888BlueScreen),
            10 => Ok(Self::Bgr888BlueScreen),
            11 => Ok(Self::Argb8888),
            12 => Ok(Self::Bgra8888),
            13 => Ok(Self::Dxt1),
            14 => Ok(Self::Dxt3),
            15 => Ok(Self::Dxt5),
            16 => Ok(Self::Bgrx8888),
            19 => Ok(Self::Bgra4444),
            20 => Ok(Self::Dxt1OneBitAlpha),
            21 => Ok(Self::Bgra5551),
            22 => Ok(Self::Uv88),
            other => Err(SourceEngineError::UnsupportedFormat(format!(
                "Unsupported VTF image format code {other}"
            ))),
        }
    }
}

/// Decoded full-resolution (mip 0, frame 0, face 0) VTF texture in straight `RGBA8888`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DecodedVtfTexture {
    pub width: usize,
    pub height: usize,
    pub version_major: u32,
    pub version_minor: u32,
    pub format: SourceVtfFormat,
    pub flags: u32,
    pub mipmap_count: usize,
    pub frames: usize,
    /// Decoded straight `RGBA8888` pixels (`width * height * 4` bytes, top-to-bottom).
    pub rgba_bytes: Vec<u8>,
}

/// Pure Rust Valve VTF v7.0–v7.5 decoder.
pub struct SourceVtfReader;

const VTF_SIGNATURE: u32 = 0x0046_5456; // "VTF\0"
const FLAG_ENVMAP: u32 = 0x0000_4000;
/// Cap decoded output image at 16384x16384x4 = 1 GiB (standard Source textures are <= 4096).
const MAX_DECODED_RGBA_BYTES: usize = 256 * 1024 * 1024;

impl SourceVtfReader {
    /// Decodes a VTF v7.0–v7.5 binary buffer to straight `RGBA8888`.
    pub fn decode(vtf_bytes: &[u8]) -> Result<DecodedVtfTexture, SourceEngineError> {
        if vtf_bytes.len() < 64 {
            return Err(SourceEngineError::InvalidData(format!(
                "VTF buffer too small ({} bytes)",
                vtf_bytes.len()
            )));
        }

        let sig = read_u32_le(vtf_bytes, 0)?;
        if sig != VTF_SIGNATURE {
            return Err(SourceEngineError::InvalidData(format!(
                "Invalid VTF signature 0x{sig:08X}"
            )));
        }

        let version_major = read_u32_le(vtf_bytes, 4)?;
        let version_minor = read_u32_le(vtf_bytes, 8)?;
        if version_major != 7 || version_minor > 5 {
            return Err(SourceEngineError::UnsupportedVersion(format!(
                "Unsupported VTF version {version_major}.{version_minor}"
            )));
        }

        let header_size = read_u32_le(vtf_bytes, 12)? as usize;
        if header_size < 63 || header_size > vtf_bytes.len() {
            return Err(SourceEngineError::InvalidData(format!(
                "Invalid VTF header size {header_size} (file len {})",
                vtf_bytes.len()
            )));
        }

        let width = read_u16_le(vtf_bytes, 16)? as usize;
        let height = read_u16_le(vtf_bytes, 18)? as usize;
        let flags = read_u32_le(vtf_bytes, 20)?;
        let frames = (read_u16_le(vtf_bytes, 24)? as usize).max(1);
        let first_frame = read_u16_le(vtf_bytes, 26)?;

        let high_res_format = SourceVtfFormat::from_raw(read_i32_le(vtf_bytes, 52)?)?;
        let mipmap_count = (vtf_bytes[56] as usize).max(1);
        let low_res_raw = read_i32_le(vtf_bytes, 57)?;
        let low_res_format = SourceVtfFormat::from_raw(low_res_raw).unwrap_or(SourceVtfFormat::None);
        let low_res_width = vtf_bytes[61] as usize;
        let low_res_height = vtf_bytes[62] as usize;

        let depth = if version_minor >= 2 && header_size >= 65 && vtf_bytes.len() >= 65 {
            (read_u16_le(vtf_bytes, 63)? as usize).max(1)
        } else {
            1
        };

        if width == 0 || height == 0 {
            return Err(SourceEngineError::InvalidData(format!(
                "Invalid VTF dimensions {width}x{height}"
            )));
        }

        // Locate high-res image data start (VTF 7.3+ resource directory or legacy header + thumbnail)
        let mut high_res_data_start: Option<usize> = None;
        if version_minor >= 3 && header_size >= 80 && vtf_bytes.len() >= 80 {
            let num_resources = read_u32_le(vtf_bytes, 68)? as usize;
            let res_base = 80usize;
            let max_entries = (vtf_bytes.len().saturating_sub(res_base)) / 8;
            let count = num_resources.min(max_entries);
            for r in 0..count {
                let ro = res_base + r * 8;
                let tag0 = vtf_bytes[ro];
                let tag1 = vtf_bytes[ro + 1];
                let tag2 = vtf_bytes[ro + 2];
                let res_flags = vtf_bytes[ro + 3];
                let res_data = read_u32_le(vtf_bytes, ro + 4)? as usize;
                if tag0 == 0x30 && tag1 == 0x00 && tag2 == 0x00 && (res_flags & 0x02) == 0 {
                    high_res_data_start = Some(res_data);
                    break;
                }
            }
        }

        let high_res_start = match high_res_data_start {
            Some(off) => off,
            None => {
                let low_res_bytes = if low_res_format != SourceVtfFormat::None
                    && low_res_width > 0
                    && low_res_height > 0
                {
                    Self::compute_image_byte_size(low_res_width, low_res_height, low_res_format)?
                } else {
                    0
                };
                header_size.checked_add(low_res_bytes).ok_or_else(|| {
                    SourceEngineError::BoundsOverflow(
                        "VTF high-res data offset overflow".to_owned(),
                    )
                })?
            }
        };

        let mut faces: usize = if (flags & FLAG_ENVMAP) != 0 {
            if (1..=4).contains(&version_minor) && first_frame != 0xFFFF {
                7
            } else {
                6
            }
        } else {
            1
        };

        let mip0_size = Self::compute_image_byte_size(width, height, high_res_format)?;
        let mut mip0_offset = compute_mip0_offset(
            high_res_start,
            width,
            height,
            depth,
            mipmap_count,
            frames,
            faces,
            high_res_format,
        )?;

        let mut mip0_end = mip0_offset.checked_add(mip0_size);
        if mip0_end.is_none() || mip0_end.unwrap() > vtf_bytes.len() {
            // Retry with 6 faces if 7-face cubemap heuristic overshot
            if faces == 7 {
                faces = 6;
                mip0_offset = compute_mip0_offset(
                    high_res_start,
                    width,
                    height,
                    depth,
                    mipmap_count,
                    frames,
                    faces,
                    high_res_format,
                )?;
                mip0_end = mip0_offset.checked_add(mip0_size);
            }

            match mip0_end {
                Some(end) if end <= vtf_bytes.len() => {}
                _ => {
                    return Err(SourceEngineError::BoundsOverflow(format!(
                        "VTF mip0 data out of range: offset={mip0_offset}, size={mip0_size}, file_len={}, fmt={high_res_format:?}, {width}x{height}, mips={mipmap_count}",
                        vtf_bytes.len()
                    )));
                }
            }
        }

        let mip0_end = mip0_end.unwrap();
        let rgba = decode_surface(&vtf_bytes[mip0_offset..mip0_end], width, height, high_res_format)?;

        Ok(DecodedVtfTexture {
            width,
            height,
            version_major,
            version_minor,
            format: high_res_format,
            flags,
            mipmap_count,
            frames,
            rgba_bytes: rgba,
        })
    }

    /// Reads and decodes a VTF file from disk.
    pub fn load(vtf_path: impl AsRef<Path>) -> Result<DecodedVtfTexture, SourceEngineError> {
        let bytes = fs::read(vtf_path)?;
        Self::decode(&bytes)
    }

    /// Computes the exact byte size of a single 2D surface slice for `format` using checked math.
    pub fn compute_image_byte_size(
        width: usize,
        height: usize,
        format: SourceVtfFormat,
    ) -> Result<usize, SourceEngineError> {
        let pixels = width.checked_mul(height).ok_or_else(|| {
            SourceEngineError::BoundsOverflow(format!("VTF dimension overflow {width}x{height}"))
        })?;

        let bytes = match format {
            SourceVtfFormat::Rgba8888
            | SourceVtfFormat::Abgr8888
            | SourceVtfFormat::Argb8888
            | SourceVtfFormat::Bgra8888
            | SourceVtfFormat::Bgrx8888 => pixels.checked_mul(4),

            SourceVtfFormat::Rgb888
            | SourceVtfFormat::Bgr888
            | SourceVtfFormat::Rgb888BlueScreen
            | SourceVtfFormat::Bgr888BlueScreen => pixels.checked_mul(3),

            SourceVtfFormat::Ia88
            | SourceVtfFormat::Rgb565
            | SourceVtfFormat::Bgra4444
            | SourceVtfFormat::Bgra5551
            | SourceVtfFormat::Uv88 => pixels.checked_mul(2),

            SourceVtfFormat::I8 | SourceVtfFormat::A8 | SourceVtfFormat::P8 => Some(pixels),

            SourceVtfFormat::Dxt1 | SourceVtfFormat::Dxt1OneBitAlpha => {
                let bx = width.div_ceil(4).max(1);
                let by = height.div_ceil(4).max(1);
                bx.checked_mul(by).and_then(|b| b.checked_mul(8))
            }

            SourceVtfFormat::Dxt3 | SourceVtfFormat::Dxt5 => {
                let bx = width.div_ceil(4).max(1);
                let by = height.div_ceil(4).max(1);
                bx.checked_mul(by).and_then(|b| b.checked_mul(16))
            }

            SourceVtfFormat::None => {
                return Err(SourceEngineError::UnsupportedFormat(
                    "Unsupported VTF image format: None (-1)".to_owned(),
                ));
            }
        };

        bytes.ok_or_else(|| {
            SourceEngineError::BoundsOverflow(format!(
                "VTF surface byte size overflow for {width}x{height} {format:?}"
            ))
        })
    }
}

#[allow(clippy::too_many_arguments)]
fn compute_mip0_offset(
    high_res_start: usize,
    width: usize,
    height: usize,
    depth: usize,
    mipmap_count: usize,
    frames: usize,
    faces: usize,
    format: SourceVtfFormat,
) -> Result<usize, SourceEngineError> {
    let mut offset = high_res_start;
    for mip in (1..mipmap_count).rev() {
        let shift = mip.min(30);
        let mw = (width >> shift).max(1);
        let mh = (height >> shift).max(1);
        let md = (depth >> shift).max(1);
        let slice_bytes = SourceVtfReader::compute_image_byte_size(mw, mh, format)?;
        let mip_total = slice_bytes
            .checked_mul(frames)
            .and_then(|v| v.checked_mul(faces))
            .and_then(|v| v.checked_mul(md))
            .ok_or_else(|| {
                SourceEngineError::BoundsOverflow("VTF mipmap offset multiplication overflow".to_owned())
            })?;
        offset = offset.checked_add(mip_total).ok_or_else(|| {
            SourceEngineError::BoundsOverflow("VTF mipmap offset accumulation overflow".to_owned())
        })?;
    }
    Ok(offset)
}

fn decode_surface(
    src: &[u8],
    width: usize,
    height: usize,
    format: SourceVtfFormat,
) -> Result<Vec<u8>, SourceEngineError> {
    let pixel_count = width.checked_mul(height).ok_or_else(|| {
        SourceEngineError::BoundsOverflow(format!("VTF pixel count overflow {width}x{height}"))
    })?;
    let rgba_len = pixel_count.checked_mul(4).ok_or_else(|| {
        SourceEngineError::BoundsOverflow(format!("VTF RGBA buffer overflow {width}x{height}"))
    })?;
    if rgba_len > MAX_DECODED_RGBA_BYTES {
        return Err(SourceEngineError::BoundsOverflow(format!(
            "Decoded VTF RGBA size {rgba_len} exceeds safety limit"
        )));
    }

    let mut rgba = vec![0u8; rgba_len];

    match format {
        SourceVtfFormat::Rgba8888 => {
            rgba.copy_from_slice(&src[..rgba_len]);
        }
        SourceVtfFormat::Abgr8888 => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(4)) {
                dst_px[0] = src_px[3]; // R
                dst_px[1] = src_px[2]; // G
                dst_px[2] = src_px[1]; // B
                dst_px[3] = src_px[0]; // A
            }
        }
        SourceVtfFormat::Argb8888 => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(4)) {
                dst_px[0] = src_px[1]; // R
                dst_px[1] = src_px[2]; // G
                dst_px[2] = src_px[3]; // B
                dst_px[3] = src_px[0]; // A
            }
        }
        SourceVtfFormat::Bgra8888 => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(4)) {
                dst_px[0] = src_px[2]; // R
                dst_px[1] = src_px[1]; // G
                dst_px[2] = src_px[0]; // B
                dst_px[3] = src_px[3]; // A
            }
        }
        SourceVtfFormat::Bgrx8888 => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(4)) {
                dst_px[0] = src_px[2];
                dst_px[1] = src_px[1];
                dst_px[2] = src_px[0];
                dst_px[3] = 255;
            }
        }
        SourceVtfFormat::Rgb888 | SourceVtfFormat::Rgb888BlueScreen => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(3)) {
                dst_px[0] = src_px[0];
                dst_px[1] = src_px[1];
                dst_px[2] = src_px[2];
                dst_px[3] = 255;
            }
        }
        SourceVtfFormat::Bgr888 | SourceVtfFormat::Bgr888BlueScreen => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(3)) {
                dst_px[0] = src_px[2];
                dst_px[1] = src_px[1];
                dst_px[2] = src_px[0];
                dst_px[3] = 255;
            }
        }
        SourceVtfFormat::I8 => {
            for (dst_px, &v) in rgba.chunks_exact_mut(4).zip(src.iter()) {
                dst_px[0] = v;
                dst_px[1] = v;
                dst_px[2] = v;
                dst_px[3] = 255;
            }
        }
        SourceVtfFormat::Ia88 => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(2)) {
                let v = src_px[0];
                dst_px[0] = v;
                dst_px[1] = v;
                dst_px[2] = v;
                dst_px[3] = src_px[1];
            }
        }
        SourceVtfFormat::A8 => {
            for (dst_px, &a) in rgba.chunks_exact_mut(4).zip(src.iter()) {
                dst_px[0] = 255;
                dst_px[1] = 255;
                dst_px[2] = 255;
                dst_px[3] = a;
            }
        }
        SourceVtfFormat::Rgb565 => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(2)) {
                let px = u16::from_le_bytes([src_px[0], src_px[1]]);
                dst_px[0] = ((((px >> 11) & 0x1F) as u32) * 255 / 31) as u8;
                dst_px[1] = ((((px >> 5) & 0x3F) as u32) * 255 / 63) as u8;
                dst_px[2] = (((px & 0x1F) as u32) * 255 / 31) as u8;
                dst_px[3] = 255;
            }
        }
        SourceVtfFormat::Bgra4444 => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(2)) {
                let px = u16::from_le_bytes([src_px[0], src_px[1]]);
                dst_px[0] = (((px >> 8) & 0x0F) * 17) as u8;
                dst_px[1] = (((px >> 4) & 0x0F) * 17) as u8;
                dst_px[2] = ((px & 0x0F) * 17) as u8;
                dst_px[3] = (((px >> 12) & 0x0F) * 17) as u8;
            }
        }
        SourceVtfFormat::Bgra5551 => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(2)) {
                let px = u16::from_le_bytes([src_px[0], src_px[1]]);
                dst_px[0] = ((((px >> 10) & 0x1F) as u32) * 255 / 31) as u8;
                dst_px[1] = ((((px >> 5) & 0x1F) as u32) * 255 / 31) as u8;
                dst_px[2] = (((px & 0x1F) as u32) * 255 / 31) as u8;
                dst_px[3] = if (px & 0x8000) != 0 { 255 } else { 0 };
            }
        }
        SourceVtfFormat::Uv88 => {
            for (dst_px, src_px) in rgba.chunks_exact_mut(4).zip(src.chunks_exact(2)) {
                dst_px[0] = src_px[0].wrapping_add(128);
                dst_px[1] = src_px[1].wrapping_add(128);
                dst_px[2] = 255;
                dst_px[3] = 255;
            }
        }
        SourceVtfFormat::Dxt1 | SourceVtfFormat::Dxt1OneBitAlpha => {
            decode_dxt1(src, width, height, &mut rgba);
        }
        SourceVtfFormat::Dxt3 => {
            decode_dxt3(src, width, height, &mut rgba);
        }
        SourceVtfFormat::Dxt5 => {
            decode_dxt5(src, width, height, &mut rgba);
        }
        SourceVtfFormat::P8 | SourceVtfFormat::None => {
            return Err(SourceEngineError::UnsupportedFormat(format!(
                "Unsupported VTF decode format: {format:?} ({})",
                format as i32
            )));
        }
    }

    Ok(rgba)
}

fn decode_dxt1(src: &[u8], width: usize, height: usize, dst: &mut [u8]) {
    let blocks_x = width.div_ceil(4).max(1);
    let blocks_y = height.div_ceil(4).max(1);
    let mut palette = [0u8; 16];
    let mut offset = 0usize;

    for by in 0..blocks_y {
        for bx in 0..blocks_x {
            let blk = &src[offset..offset + 8];
            offset += 8;

            let c0 = u16::from_le_bytes([blk[0], blk[1]]);
            let c1 = u16::from_le_bytes([blk[2], blk[3]]);
            let indices = u32::from_le_bytes([blk[4], blk[5], blk[6], blk[7]]);

            let (r0, g0, b0) = unpack_rgb565(c0);
            let (r1, g1, b1) = unpack_rgb565(c1);

            palette[0] = r0;
            palette[1] = g0;
            palette[2] = b0;
            palette[3] = 255;
            palette[4] = r1;
            palette[5] = g1;
            palette[6] = b1;
            palette[7] = 255;

            if c0 > c1 {
                palette[8] = ((2 * r0 as u32 + r1 as u32 + 1) / 3) as u8;
                palette[9] = ((2 * g0 as u32 + g1 as u32 + 1) / 3) as u8;
                palette[10] = ((2 * b0 as u32 + b1 as u32 + 1) / 3) as u8;
                palette[11] = 255;

                palette[12] = ((r0 as u32 + 2 * r1 as u32 + 1) / 3) as u8;
                palette[13] = ((g0 as u32 + 2 * g1 as u32 + 1) / 3) as u8;
                palette[14] = ((b0 as u32 + 2 * b1 as u32 + 1) / 3) as u8;
                palette[15] = 255;
            } else {
                palette[8] = ((r0 as u32 + r1 as u32) / 2) as u8;
                palette[9] = ((g0 as u32 + g1 as u32) / 2) as u8;
                palette[10] = ((b0 as u32 + b1 as u32) / 2) as u8;
                palette[11] = 255;

                palette[12] = 0;
                palette[13] = 0;
                palette[14] = 0;
                palette[15] = 0;
            }

            for py in 0..4 {
                let y = by * 4 + py;
                if y >= height {
                    continue;
                }
                for px in 0..4 {
                    let x = bx * 4 + px;
                    if x >= width {
                        continue;
                    }
                    let code = ((indices >> (2 * (py * 4 + px))) & 0x3) as usize;
                    let di = (y * width + x) * 4;
                    let pi = code * 4;
                    dst[di] = palette[pi];
                    dst[di + 1] = palette[pi + 1];
                    dst[di + 2] = palette[pi + 2];
                    dst[di + 3] = palette[pi + 3];
                }
            }
        }
    }
}

fn decode_dxt3(src: &[u8], width: usize, height: usize, dst: &mut [u8]) {
    let blocks_x = width.div_ceil(4).max(1);
    let blocks_y = height.div_ceil(4).max(1);
    let mut palette = [0u8; 12];
    let mut offset = 0usize;

    for by in 0..blocks_y {
        for bx in 0..blocks_x {
            let blk = &src[offset..offset + 16];
            offset += 16;

            let alpha_bits = u64::from_le_bytes([
                blk[0], blk[1], blk[2], blk[3], blk[4], blk[5], blk[6], blk[7],
            ]);
            let c0 = u16::from_le_bytes([blk[8], blk[9]]);
            let c1 = u16::from_le_bytes([blk[10], blk[11]]);
            let color_indices = u32::from_le_bytes([blk[12], blk[13], blk[14], blk[15]]);

            build_4color_palette(c0, c1, &mut palette);

            for py in 0..4 {
                let y = by * 4 + py;
                if y >= height {
                    continue;
                }
                for px in 0..4 {
                    let x = bx * 4 + px;
                    if x >= width {
                        continue;
                    }
                    let bit_idx = py * 4 + px;
                    let code = ((color_indices >> (2 * bit_idx)) & 0x3) as usize;
                    let a4 = ((alpha_bits >> (4 * bit_idx)) & 0xF) as u8;
                    let alpha = (a4 << 4) | a4;

                    let di = (y * width + x) * 4;
                    let pi = code * 3;
                    dst[di] = palette[pi];
                    dst[di + 1] = palette[pi + 1];
                    dst[di + 2] = palette[pi + 2];
                    dst[di + 3] = alpha;
                }
            }
        }
    }
}

fn decode_dxt5(src: &[u8], width: usize, height: usize, dst: &mut [u8]) {
    let blocks_x = width.div_ceil(4).max(1);
    let blocks_y = height.div_ceil(4).max(1);
    let mut alpha_lut = [0u8; 8];
    let mut palette = [0u8; 12];
    let mut offset = 0usize;

    for by in 0..blocks_y {
        for bx in 0..blocks_x {
            let blk = &src[offset..offset + 16];
            offset += 16;

            let a0 = blk[0];
            let a1 = blk[1];
            alpha_lut[0] = a0;
            alpha_lut[1] = a1;
            if a0 > a1 {
                alpha_lut[2] = ((6 * a0 as u32 + a1 as u32 + 3) / 7) as u8;
                alpha_lut[3] = ((5 * a0 as u32 + 2 * a1 as u32 + 3) / 7) as u8;
                alpha_lut[4] = ((4 * a0 as u32 + 3 * a1 as u32 + 3) / 7) as u8;
                alpha_lut[5] = ((3 * a0 as u32 + 4 * a1 as u32 + 3) / 7) as u8;
                alpha_lut[6] = ((2 * a0 as u32 + 5 * a1 as u32 + 3) / 7) as u8;
                alpha_lut[7] = ((a0 as u32 + 6 * a1 as u32 + 3) / 7) as u8;
            } else {
                alpha_lut[2] = ((4 * a0 as u32 + a1 as u32 + 2) / 5) as u8;
                alpha_lut[3] = ((3 * a0 as u32 + 2 * a1 as u32 + 2) / 5) as u8;
                alpha_lut[4] = ((2 * a0 as u32 + 3 * a1 as u32 + 2) / 5) as u8;
                alpha_lut[5] = ((a0 as u32 + 4 * a1 as u32 + 2) / 5) as u8;
                alpha_lut[6] = 0;
                alpha_lut[7] = 255;
            }

            let alpha_indices: u64 = (blk[2] as u64)
                | ((blk[3] as u64) << 8)
                | ((blk[4] as u64) << 16)
                | ((blk[5] as u64) << 24)
                | ((blk[6] as u64) << 32)
                | ((blk[7] as u64) << 40);

            let c0 = u16::from_le_bytes([blk[8], blk[9]]);
            let c1 = u16::from_le_bytes([blk[10], blk[11]]);
            let color_indices = u32::from_le_bytes([blk[12], blk[13], blk[14], blk[15]]);

            build_4color_palette(c0, c1, &mut palette);

            for py in 0..4 {
                let y = by * 4 + py;
                if y >= height {
                    continue;
                }
                for px in 0..4 {
                    let x = bx * 4 + px;
                    if x >= width {
                        continue;
                    }
                    let bit_idx = py * 4 + px;
                    let color_code = ((color_indices >> (2 * bit_idx)) & 0x3) as usize;
                    let alpha_code = ((alpha_indices >> (3 * bit_idx)) & 0x7) as usize;

                    let di = (y * width + x) * 4;
                    let pi = color_code * 3;
                    dst[di] = palette[pi];
                    dst[di + 1] = palette[pi + 1];
                    dst[di + 2] = palette[pi + 2];
                    dst[di + 3] = alpha_lut[alpha_code];
                }
            }
        }
    }
}

#[inline]
fn build_4color_palette(c0: u16, c1: u16, palette: &mut [u8; 12]) {
    let (r0, g0, b0) = unpack_rgb565(c0);
    let (r1, g1, b1) = unpack_rgb565(c1);

    palette[0] = r0;
    palette[1] = g0;
    palette[2] = b0;
    palette[3] = r1;
    palette[4] = g1;
    palette[5] = b1;
    palette[6] = ((2 * r0 as u32 + r1 as u32 + 1) / 3) as u8;
    palette[7] = ((2 * g0 as u32 + g1 as u32 + 1) / 3) as u8;
    palette[8] = ((2 * b0 as u32 + b1 as u32 + 1) / 3) as u8;
    palette[9] = ((r0 as u32 + 2 * r1 as u32 + 1) / 3) as u8;
    palette[10] = ((g0 as u32 + 2 * g1 as u32 + 1) / 3) as u8;
    palette[11] = ((b0 as u32 + 2 * b1 as u32 + 1) / 3) as u8;
}

#[inline]
fn unpack_rgb565(c: u16) -> (u8, u8, u8) {
    let r5 = ((c >> 11) & 0x1F) as u8;
    let g6 = ((c >> 5) & 0x3F) as u8;
    let b5 = (c & 0x1F) as u8;
    (
        (r5 << 3) | (r5 >> 2),
        (g6 << 2) | (g6 >> 4),
        (b5 << 3) | (b5 >> 2),
    )
}

#[inline]
fn read_u16_le(buf: &[u8], off: usize) -> Result<u16, SourceEngineError> {
    let end = off
        .checked_add(2)
        .ok_or_else(|| SourceEngineError::BoundsOverflow("u16 offset overflow".to_owned()))?;
    if end > buf.len() {
        return Err(SourceEngineError::BoundsOverflow(format!(
            "u16 read out of bounds at {off}"
        )));
    }
    Ok(u16::from_le_bytes([buf[off], buf[off + 1]]))
}

#[inline]
fn read_u32_le(buf: &[u8], off: usize) -> Result<u32, SourceEngineError> {
    let end = off
        .checked_add(4)
        .ok_or_else(|| SourceEngineError::BoundsOverflow("u32 offset overflow".to_owned()))?;
    if end > buf.len() {
        return Err(SourceEngineError::BoundsOverflow(format!(
            "u32 read out of bounds at {off}"
        )));
    }
    Ok(u32::from_le_bytes([
        buf[off],
        buf[off + 1],
        buf[off + 2],
        buf[off + 3],
    ]))
}

#[inline]
fn read_i32_le(buf: &[u8], off: usize) -> Result<i32, SourceEngineError> {
    Ok(read_u32_le(buf, off)? as i32)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::formats::{VtfEncodeOptions, VtfWriter};

    fn build_synthetic_vtf72(
        width: u16,
        height: u16,
        format: SourceVtfFormat,
        payload: &[u8],
    ) -> Vec<u8> {
        let mut buf = vec![0u8; 80 + payload.len()];
        buf[0..4].copy_from_slice(&VTF_SIGNATURE.to_le_bytes());
        buf[4..8].copy_from_slice(&7u32.to_le_bytes());
        buf[8..12].copy_from_slice(&2u32.to_le_bytes());
        buf[12..16].copy_from_slice(&80u32.to_le_bytes());
        buf[16..18].copy_from_slice(&width.to_le_bytes());
        buf[18..20].copy_from_slice(&height.to_le_bytes());
        buf[24..26].copy_from_slice(&1u16.to_le_bytes()); // frames
        buf[52..56].copy_from_slice(&(format as i32).to_le_bytes());
        buf[56] = 1; // mipmap_count
        buf[57..61].copy_from_slice(&(-1i32).to_le_bytes()); // lowResFormat = None
        buf[63..65].copy_from_slice(&1u16.to_le_bytes()); // depth
        buf[80..].copy_from_slice(payload);
        buf
    }

    #[test]
    fn roundtrip_with_vtf_writer_dxt1_dxt5_bgra8() {
        // 8x8 solid coral pixel (240, 120, 60, 255) for DXT1
        let mut solid_opaque = Vec::with_capacity(8 * 8 * 4);
        for _ in 0..64 {
            solid_opaque.extend_from_slice(&[240, 120, 60, 255]);
        }

        let dxt1_enc = VtfWriter::encode_rgba(
            &solid_opaque,
            8,
            8,
            &VtfEncodeOptions {
                compress: true,
                generate_mipmaps: true,
                ..Default::default()
            },
        );
        let dxt1_dec = SourceVtfReader::decode(&dxt1_enc.vtf_bytes).unwrap();
        assert_eq!(dxt1_dec.width, 8);
        assert_eq!(dxt1_dec.height, 8);
        assert_eq!(dxt1_dec.format, SourceVtfFormat::Dxt1);
        assert_eq!(dxt1_dec.rgba_bytes.len(), 8 * 8 * 4);
        assert!((dxt1_dec.rgba_bytes[0] as i32 - 240).abs() <= 8);
        assert!((dxt1_dec.rgba_bytes[1] as i32 - 120).abs() <= 8);
        assert!((dxt1_dec.rgba_bytes[2] as i32 - 60).abs() <= 8);
        assert_eq!(dxt1_dec.rgba_bytes[3], 255);

        // 8x8 translucent pixel (32, 160, 224, 128) for DXT5
        let mut semi = Vec::with_capacity(8 * 8 * 4);
        for _ in 0..64 {
            semi.extend_from_slice(&[32, 160, 224, 128]);
        }
        let dxt5_enc = VtfWriter::encode_rgba(
            &semi,
            8,
            8,
            &VtfEncodeOptions {
                compress: true,
                require_alpha_channel: true,
                generate_mipmaps: true,
                ..Default::default()
            },
        );
        let dxt5_dec = SourceVtfReader::decode(&dxt5_enc.vtf_bytes).unwrap();
        assert_eq!(dxt5_dec.format, SourceVtfFormat::Dxt5);
        assert!((dxt5_dec.rgba_bytes[3] as i32 - 128).abs() <= 4);

        // Uncompressed BGRA8888 exact round-trip
        let bgra_enc = VtfWriter::encode_rgba(
            &semi,
            8,
            8,
            &VtfEncodeOptions {
                force_uncompressed: true,
                generate_mipmaps: true,
                ..Default::default()
            },
        );
        let bgra_dec = SourceVtfReader::decode(&bgra_enc.vtf_bytes).unwrap();
        assert_eq!(bgra_dec.format, SourceVtfFormat::Bgra8888);
        assert_eq!(bgra_dec.rgba_bytes, semi);
    }

    #[test]
    fn decodes_uncompressed_and_dxt3_and_v74_resource_directory() {
        // RGBA8888, ABGR8888, ARGB8888, BGR888, BGRX8888, RGB888, DXT3
        let rgba_in = [10u8, 20, 30, 40];
        let dec_rgba = SourceVtfReader::decode(&build_synthetic_vtf72(
            1,
            1,
            SourceVtfFormat::Rgba8888,
            &rgba_in,
        ))
        .unwrap();
        assert_eq!(dec_rgba.rgba_bytes, rgba_in);

        let dec_abgr = SourceVtfReader::decode(&build_synthetic_vtf72(
            1,
            1,
            SourceVtfFormat::Abgr8888,
            &[40, 30, 20, 10],
        ))
        .unwrap();
        assert_eq!(dec_abgr.rgba_bytes, [10, 20, 30, 40]);

        let dec_argb = SourceVtfReader::decode(&build_synthetic_vtf72(
            1,
            1,
            SourceVtfFormat::Argb8888,
            &[40, 10, 20, 30],
        ))
        .unwrap();
        assert_eq!(dec_argb.rgba_bytes, [10, 20, 30, 40]);

        let dec_bgrx = SourceVtfReader::decode(&build_synthetic_vtf72(
            1,
            1,
            SourceVtfFormat::Bgrx8888,
            &[30, 20, 10, 0],
        ))
        .unwrap();
        assert_eq!(dec_bgrx.rgba_bytes, [10, 20, 30, 255]);

        let dec_bgr = SourceVtfReader::decode(&build_synthetic_vtf72(
            1,
            1,
            SourceVtfFormat::Bgr888,
            &[30, 20, 10],
        ))
        .unwrap();
        assert_eq!(dec_bgr.rgba_bytes, [10, 20, 30, 255]);

        // DXT3 4x4 block: explicit 4-bit alpha = 0xA (170), pure red RGB565 (0xF800)
        let mut dxt3_blk = [0u8; 16];
        dxt3_blk[0..8].copy_from_slice(&0xAAAA_AAAA_AAAA_AAAAu64.to_le_bytes());
        dxt3_blk[8..10].copy_from_slice(&0xF800u16.to_le_bytes());
        dxt3_blk[10..12].copy_from_slice(&0x001Fu16.to_le_bytes());
        dxt3_blk[12..16].copy_from_slice(&0u32.to_le_bytes()); // all code 0 -> c0 = red
        let dec_dxt3 = SourceVtfReader::decode(&build_synthetic_vtf72(
            4,
            4,
            SourceVtfFormat::Dxt3,
            &dxt3_blk,
        ))
        .unwrap();
        assert_eq!(&dec_dxt3.rgba_bytes[0..4], &[255, 0, 0, 170]);

        // VTF 7.4 resource directory pointing high-res data to offset 96
        let mut v74 = vec![0u8; 96 + 4];
        v74[0..4].copy_from_slice(&VTF_SIGNATURE.to_le_bytes());
        v74[4..8].copy_from_slice(&7u32.to_le_bytes());
        v74[8..12].copy_from_slice(&4u32.to_le_bytes());
        v74[12..16].copy_from_slice(&88u32.to_le_bytes());
        v74[16..18].copy_from_slice(&1u16.to_le_bytes());
        v74[18..20].copy_from_slice(&1u16.to_le_bytes());
        v74[24..26].copy_from_slice(&1u16.to_le_bytes());
        v74[52..56].copy_from_slice(&(SourceVtfFormat::Rgba8888 as i32).to_le_bytes());
        v74[56] = 1;
        v74[57..61].copy_from_slice(&(-1i32).to_le_bytes());
        v74[63..65].copy_from_slice(&1u16.to_le_bytes());
        v74[68..72].copy_from_slice(&1u32.to_le_bytes()); // numResources = 1
        v74[80] = 0x30; // high-res image resource tag
        v74[84..88].copy_from_slice(&96u32.to_le_bytes()); // offset 96
        v74[96..100].copy_from_slice(&[99, 88, 77, 66]);
        let dec_v74 = SourceVtfReader::decode(&v74).unwrap();
        assert_eq!(dec_v74.version_minor, 4);
        assert_eq!(dec_v74.rgba_bytes, [99, 88, 77, 66]);
    }

    #[test]
    fn rejects_malformed_vtf_safely() {
        assert!(SourceVtfReader::decode(&[0u8; 10]).is_err());
        let mut bad = vec![0u8; 80];
        bad[0..4].copy_from_slice(&VTF_SIGNATURE.to_le_bytes());
        bad[4..8].copy_from_slice(&7u32.to_le_bytes());
        bad[8..12].copy_from_slice(&2u32.to_le_bytes());
        bad[12..16].copy_from_slice(&80u32.to_le_bytes());
        bad[16..18].copy_from_slice(&4096u16.to_le_bytes());
        bad[18..20].copy_from_slice(&4096u16.to_le_bytes());
        bad[52..56].copy_from_slice(&(SourceVtfFormat::Rgba8888 as i32).to_le_bytes());
        bad[56] = 255; // huge mip count must not shift-panic!
        bad[57..61].copy_from_slice(&(-1i32).to_le_bytes());
        assert!(SourceVtfReader::decode(&bad).is_err());
    }
}
