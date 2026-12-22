//! Pure Rust Source Engine VTF v7.2 encoder supporting BGR888, BGRA8888, DXT1 (BC1), and DXT5 (BC3).
//!
//! Includes mipmap pyramid generation (alpha-weighted 2x box downsampling), 8-connected cutout
//! alpha-bleed RGB dilation, C1-continuous hue-preserving highlight roll-off, built-in
//! `lightwarp_anime.vtf` / `flat_lightwarp.vtf` / `flat_normal.vtf` generators, legacy VGUI
//! helpers, TGA writer, and Baseline RGB JPEG encoding for `addonimage.jpg`.

use std::ops::{BitAnd, BitAndAssign, BitOr, BitOrAssign};

use image::codecs::jpeg::JpegEncoder;
use image::ExtendedColorType;

use crate::formats::dxt_encoder::DxtEncoder;

/// Source Engine VTF image format identifier (matches Valve `ImageFormat` enum).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(i32)]
pub enum VtfImageFormat {
    None = -1,
    Bgr888 = 3,
    Bgra8888 = 12,
    Dxt1 = 13,
    Dxt5 = 15,
}

/// Source Engine VTF texture flags bitmask.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct VtfFlags(pub u32);

impl VtfFlags {
    pub const NONE: Self = Self(0);
    pub const POINT_SAMPLE: Self = Self(0x0000_0001);
    pub const TRILINEAR: Self = Self(0x0000_0002);
    pub const CLAMP_S: Self = Self(0x0000_0004);
    pub const CLAMP_T: Self = Self(0x0000_0008);
    pub const ANISOTROPIC: Self = Self(0x0000_0010);
    pub const NO_MIP: Self = Self(0x0000_0100);
    pub const NO_LOD: Self = Self(0x0000_0200);
    pub const EIGHT_BIT_ALPHA: Self = Self(0x0000_2000);

    #[inline]
    pub const fn bits(self) -> u32 {
        self.0
    }

    #[inline]
    pub const fn contains(self, other: Self) -> bool {
        (self.0 & other.0) == other.0
    }
}

impl BitOr for VtfFlags {
    type Output = Self;
    #[inline]
    fn bitor(self, rhs: Self) -> Self::Output {
        Self(self.0 | rhs.0)
    }
}

impl BitOrAssign for VtfFlags {
    #[inline]
    fn bitor_assign(&mut self, rhs: Self) {
        self.0 |= rhs.0;
    }
}

impl BitAnd for VtfFlags {
    type Output = Self;
    #[inline]
    fn bitand(self, rhs: Self) -> Self::Output {
        Self(self.0 & rhs.0)
    }
}

impl BitAndAssign for VtfFlags {
    #[inline]
    fn bitand_assign(&mut self, rhs: Self) {
        self.0 &= rhs.0;
    }
}

/// Options controlling VTF v7.2 encoding behavior.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct VtfEncodeOptions {
    pub max_dimension: usize,
    pub compress: bool,
    pub force_uncompressed: bool,
    pub extra_flags: VtfFlags,
    pub generate_mipmaps: bool,
    pub force_opaque_alpha: bool,
    pub apply_highlight_roll_off: bool,
    pub require_alpha_channel: bool,
}

impl Default for VtfEncodeOptions {
    fn default() -> Self {
        Self {
            max_dimension: 1024,
            compress: true,
            force_uncompressed: false,
            extra_flags: VtfFlags::NONE,
            generate_mipmaps: true,
            force_opaque_alpha: false,
            apply_highlight_roll_off: false,
            require_alpha_channel: false,
        }
    }
}

/// Result of encoding an RGBA image into a Source Engine VTF v7.2 buffer.
#[derive(Debug, Clone)]
pub struct VtfEncodeResult {
    pub vtf_bytes: Vec<u8>,
    pub width: usize,
    pub height: usize,
    pub has_alpha_cutout: bool,
    pub format: VtfImageFormat,
    pub is_soft_gradient_overlay: bool,
    pub opaque_ratio: f32,
    pub is_effectively_opaque: bool,
    pub has_any_transparent_pixel: bool,
}

/// Decoded RGBA8888 pixel buffer and dimensions.
#[derive(Debug, Clone)]
pub struct DecodedRgbaImage {
    pub rgba_bytes: Vec<u8>,
    pub width: usize,
    pub height: usize,
}

/// Pure Rust Source Engine VTF v7.2 encoder and image processing toolkit.
pub struct VtfWriter;

impl VtfWriter {
    pub const HEADER_SIZE_V72: usize = 80;

    /// Decodes PNG, JPEG, WebP, BMP (via `image`) or uncompressed 24/32-bit TGA into RGBA8888.
    pub fn decode_to_rgba(encoded_image_bytes: &[u8]) -> Result<DecodedRgbaImage, String> {
        if encoded_image_bytes.is_empty() {
            return Err("Empty image payload".to_owned());
        }
        match image::load_from_memory(encoded_image_bytes) {
            Ok(img) => {
                let rgba = img.to_rgba8();
                let (w, h) = rgba.dimensions();
                Ok(DecodedRgbaImage {
                    rgba_bytes: rgba.into_raw(),
                    width: w as usize,
                    height: h as usize,
                })
            }
            Err(primary_err) => {
                if let Some(tga) = try_decode_uncompressed_tga(encoded_image_bytes) {
                    return Ok(tga);
                }
                Err(format!("Failed to decode image bytes: {primary_err}"))
            }
        }
    }

    /// Decodes an encoded image (PNG/JPG/WebP/BMP/TGA) and encodes it as VTF v7.2.
    pub fn encode_from_image_bytes(
        encoded_image_bytes: &[u8],
        options: &VtfEncodeOptions,
    ) -> Result<VtfEncodeResult, String> {
        let decoded = Self::decode_to_rgba(encoded_image_bytes)?;
        Ok(Self::encode_rgba(
            &decoded.rgba_bytes,
            decoded.width,
            decoded.height,
            options,
        ))
    }

    /// Creates a solid-color uncompressed BGRA8888 VTF v7.2 texture.
    pub fn encode_solid_color(
        r: u8,
        g: u8,
        b: u8,
        a: u8,
        size: usize,
        apply_highlight_roll_off: bool,
    ) -> VtfEncodeResult {
        let size = size.max(1);
        let mut rgba = vec![0u8; size * size * 4];
        for px in rgba.chunks_exact_mut(4) {
            px[0] = r;
            px[1] = g;
            px[2] = b;
            px[3] = a;
        }
        let opts = VtfEncodeOptions {
            max_dimension: size,
            compress: false,
            force_uncompressed: true,
            extra_flags: VtfFlags::NONE,
            generate_mipmaps: true,
            force_opaque_alpha: false,
            apply_highlight_roll_off,
            require_alpha_channel: false,
        };
        Self::encode_rgba(&rgba, size, size, &opts)
    }

    /// Applies a hue-preserving C1-continuous soft-knee highlight roll-off to character diffuse RGBA pixels.
    ///
    /// Pixels with `max(R, G, B) <= 153` (`m <= 0.60`) are preserved 100% identically so indoor/shadow
    /// brightness never darkens or turns muddy, while bright whites/pastels (`154..=255`) roll off smoothly
    /// to max `~195`, eliminating HDR bloom blowout under outdoor sunlight and close flashlights.
    /// Must NEVER be applied to normal maps, lightwarps, VGUI portraits, or cuff caps.
    pub fn apply_highlight_roll_off_rgba(source_rgba: &[u8]) -> Vec<u8> {
        if source_rgba.len() < 4 {
            return source_rgba.to_vec();
        }

        let mut dst = source_rgba.to_vec();
        const KNEE: f32 = 0.60;
        const SPAN: f32 = 1.0 - KNEE; // 0.40
        const K: f32 = 1.4242;

        for px in dst.chunks_exact_mut(4) {
            let r = px[0];
            let g = px[1];
            let b = px[2];
            let max_byte = r.max(g).max(b);
            if max_byte <= 153 {
                continue;
            }

            let m = max_byte as f32 / 255.0;
            if m <= KNEE {
                continue;
            }

            let x = (m - KNEE) / SPAN;
            let m_out = KNEE + (SPAN * x) / (1.0 + K * x);
            let scale = m_out / m;

            px[0] = clamp_u8_round(r as f32 * scale);
            px[1] = clamp_u8_round(g as f32 * scale);
            px[2] = clamp_u8_round(b as f32 * scale);
            // Alpha untouched
        }

        dst
    }

    /// Encodes an RGBA8888 pixel buffer into a VTF v7.2 payload with power-of-two resizing,
    /// alpha analysis, optional highlight roll-off, cutout RGB bleed padding, and mipmaps.
    pub fn encode_rgba(
        source_rgba: &[u8],
        source_width: usize,
        source_height: usize,
        options: &VtfEncodeOptions,
    ) -> VtfEncodeResult {
        let target_w = Self::nearest_power_of_two(source_width.min(options.max_dimension));
        let target_h = Self::nearest_power_of_two(source_height.min(options.max_dimension));

        let mut top_rgba = if source_width == target_w && source_height == target_h {
            source_rgba.to_vec()
        } else {
            resize_rgba(source_rgba, source_width, source_height, target_w, target_h)
        };

        if options.force_opaque_alpha {
            for px in top_rgba.chunks_exact_mut(4) {
                px[3] = 255;
            }
        }

        if options.apply_highlight_roll_off {
            top_rgba = Self::apply_highlight_roll_off_rgba(&top_rgba);
        }

        let mut analysis = analyze_rgba(&top_rgba, target_w, target_h);

        if options.force_opaque_alpha {
            analysis.has_cutout_alpha = false;
            analysis.is_soft_gradient_overlay = false;
            analysis.opaque_ratio = 1.0;
            analysis.is_effectively_opaque = true;
            analysis.has_any_transparent_pixel = false;
        } else if analysis.has_cutout_alpha
            || analysis.is_soft_gradient_overlay
            || (options.require_alpha_channel && analysis.has_any_transparent_pixel)
        {
            top_rgba = Self::pad_cutout_transparent_rgb(&top_rgba, target_w, target_h, 16, 4);
        }

        let preserve_alpha = !options.force_opaque_alpha
            && (analysis.has_cutout_alpha
                || analysis.is_soft_gradient_overlay
                || (options.require_alpha_channel && analysis.has_any_transparent_pixel));

        let fmt = if options.force_uncompressed || !options.compress {
            VtfImageFormat::Bgra8888
        } else if preserve_alpha {
            VtfImageFormat::Dxt5
        } else {
            VtfImageFormat::Dxt1
        };

        let mut flags = options.extra_flags;
        if preserve_alpha || fmt == VtfImageFormat::Dxt5 {
            flags |= VtfFlags::EIGHT_BIT_ALPHA;
        }
        if !options.generate_mipmaps {
            flags |= VtfFlags::NO_MIP | VtfFlags::NO_LOD;
        }

        let vtf_bytes = Self::write_vtf_72(
            &top_rgba,
            target_w,
            target_h,
            fmt,
            flags,
            options.generate_mipmaps,
            analysis.avg_r,
            analysis.avg_g,
            analysis.avg_b,
        );

        VtfEncodeResult {
            vtf_bytes,
            width: target_w,
            height: target_h,
            has_alpha_cutout: analysis.has_cutout_alpha,
            format: fmt,
            is_soft_gradient_overlay: analysis.is_soft_gradient_overlay,
            opaque_ratio: analysis.opaque_ratio,
            is_effectively_opaque: analysis.is_effectively_opaque,
            has_any_transparent_pixel: analysis.has_any_transparent_pixel,
        }
    }

    /// Dilates valid RGB colors from visible pixels (`alpha > alpha_cutoff`) outward into
    /// neighboring transparent pixels across `passes` 8-connected iterations, preserving original
    /// alpha values. Eliminates dark/green fringe halos along cutout and soft-alpha edges during
    /// DXT5 block compression and mipmap downsampling.
    pub fn pad_cutout_transparent_rgb(
        rgba: &[u8],
        w: usize,
        h: usize,
        alpha_cutoff: u8,
        passes: usize,
    ) -> Vec<u8> {
        let pixel_count = w.saturating_mul(h);
        if w == 0 || h == 0 || passes == 0 || rgba.len() < pixel_count * 4 {
            return rgba.to_vec();
        }

        let mut cur = rgba.to_vec();
        let mut valid = vec![false; pixel_count];
        let mut valid_count = 0usize;

        for i in 0..pixel_count {
            if cur[i * 4 + 3] > alpha_cutoff {
                valid[i] = true;
                valid_count += 1;
            }
        }

        if valid_count == 0 || valid_count == pixel_count {
            return cur;
        }

        let mut next = vec![0u8; cur.len()];
        let mut next_valid = vec![false; pixel_count];

        for _ in 0..passes {
            next.copy_from_slice(&cur);
            next_valid.copy_from_slice(&valid);
            let mut changed = false;

            for y in 0..h {
                let row_offset = y * w;
                let y_min = y.saturating_sub(1);
                let y_max = (y + 1).min(h - 1);

                for x in 0..w {
                    let idx = row_offset + x;
                    if valid[idx] {
                        continue;
                    }

                    let mut sum_r = 0i32;
                    let mut sum_g = 0i32;
                    let mut sum_b = 0i32;
                    let mut sum_w = 0i32;

                    let x_min = x.saturating_sub(1);
                    let x_max = (x + 1).min(w - 1);

                    for ny in y_min..=y_max {
                        let n_row = ny * w;
                        for nx in x_min..=x_max {
                            let n_idx = n_row + nx;
                            if !valid[n_idx] {
                                continue;
                            }

                            let n_off = n_idx * 4;
                            let na = cur[n_off + 3];
                            let nw = if na > alpha_cutoff { na as i32 } else { 1 };
                            sum_r += cur[n_off] as i32 * nw;
                            sum_g += cur[n_off + 1] as i32 * nw;
                            sum_b += cur[n_off + 2] as i32 * nw;
                            sum_w += nw;
                        }
                    }

                    if sum_w > 0 {
                        let off = idx * 4;
                        let half = sum_w >> 1;
                        next[off] = ((sum_r + half) / sum_w).clamp(0, 255) as u8;
                        next[off + 1] = ((sum_g + half) / sum_w).clamp(0, 255) as u8;
                        next[off + 2] = ((sum_b + half) / sum_w).clamp(0, 255) as u8;
                        // Preserve original alpha untouched
                        next_valid[idx] = true;
                        changed = true;
                    }
                }
            }

            std::mem::swap(&mut cur, &mut next);
            std::mem::swap(&mut valid, &mut next_valid);
            if !changed {
                break;
            }
        }

        cur
    }

    /// Generates a flat 4x4 tangent-space normal map VTF (uncompressed BGR888 with
    /// `CLAMP_S | CLAMP_T | NO_MIP | NO_LOD`), encoding neutral tangent normal `(0, 0, +1)` as
    /// RGB(128, 128, 255).
    pub fn create_flat_normal_vtf() -> Vec<u8> {
        const W: usize = 4;
        const H: usize = 4;
        let mut rgba = vec![0u8; W * H * 4];
        for px in rgba.chunks_exact_mut(4) {
            px[0] = 128; // R (X = 0)
            px[1] = 128; // G (Y = 0)
            px[2] = 255; // B (Z = +1)
            px[3] = 255;
        }

        Self::write_vtf_72(
            &rgba,
            W,
            H,
            VtfImageFormat::Bgr888,
            VtfFlags::CLAMP_S | VtfFlags::CLAMP_T | VtfFlags::NO_MIP | VtfFlags::NO_LOD,
            false,
            128.0 / 255.0,
            128.0 / 255.0,
            1.0,
        )
    }

    /// Generates a flat shadowless 256x1 lightwarp VTF (uncompressed BGR888 with
    /// `CLAMP_S | CLAMP_T | NO_MIP | NO_LOD`), constant neutral RGB(124, 124, 124).
    pub fn create_flat_lightwarp_vtf() -> Vec<u8> {
        const W: usize = 256;
        const H: usize = 1;
        let mut rgba = vec![0u8; W * H * 4];
        for px in rgba.chunks_exact_mut(4) {
            px[0] = 124;
            px[1] = 124;
            px[2] = 124;
            px[3] = 255;
        }

        const REFL: f32 = 124.0 / 255.0;
        Self::write_vtf_72(
            &rgba,
            W,
            H,
            VtfImageFormat::Bgr888,
            VtfFlags::CLAMP_S | VtfFlags::CLAMP_T | VtfFlags::NO_MIP | VtfFlags::NO_LOD,
            false,
            REFL,
            REFL,
            REFL,
        )
    }

    /// Generates an anime cel-shaded 256x1 lightwarp VTF (uncompressed BGR888 with
    /// `CLAMP_S | CLAMP_T | NO_MIP | NO_LOD`), calibrated for Source VertexLitGeneric 2.0x overbright
    /// space alongside C1 highlight roll-off and `$color2 0.94`.
    pub fn create_anime_lightwarp_vtf() -> Vec<u8> {
        const W: usize = 256;
        const H: usize = 1;
        let mut rgba = vec![0u8; W * H * 4];
        for x in 0..W {
            let t = x as f32 / 255.0;
            let s = if t <= 0.18 {
                0.0
            } else {
                let u = (t - 0.18) / (1.0 - 0.18);
                // Smooth gentle anime S-curve mimicking lilToon shallow shadow step
                u * u * (3.0 - 2.0 * u)
            };

            let r = clamp_u8_round(58.0 + (66.0 - 58.0) * s);
            let g = clamp_u8_round(56.0 + (65.0 - 56.0) * s);
            let b = clamp_u8_round(60.0 + (64.0 - 60.0) * s);

            let o = x * 4;
            rgba[o] = r;
            rgba[o + 1] = g;
            rgba[o + 2] = b;
            rgba[o + 3] = 255;
        }

        Self::write_vtf_72(
            &rgba,
            W,
            H,
            VtfImageFormat::Bgr888,
            VtfFlags::CLAMP_S | VtfFlags::CLAMP_T | VtfFlags::NO_MIP | VtfFlags::NO_LOD,
            false,
            66.0 / 255.0,
            65.0 / 255.0,
            64.0 / 255.0,
        )
    }

    /// Creates the standing HUD portrait VTF (`s_panel_<codename>.vtf`, 128x128 BGRA8888).
    pub fn create_vgui_panel_vtf(source_image_bytes: Option<&[u8]>) -> Vec<u8> {
        const SIZE: usize = 128;
        let mut canvas = vec![0u8; SIZE * SIZE * 4];
        fill_rounded_rect_gradient(
            &mut canvas,
            SIZE,
            SIZE,
            0,
            0,
            (SIZE - 1) as i32,
            (SIZE - 1) as i32,
            6.0,
            (28, 37, 50),
            (20, 27, 37),
            255,
            (52, 66, 84, 255),
        );

        let portrait = prepare_character_portrait_square(source_image_bytes, SIZE, true, 6.0);
        composite_layer_over(&mut canvas, SIZE, SIZE, &portrait, SIZE, SIZE, 0, 0, false);
        encode_vgui_bgra_vtf(&canvas, SIZE, SIZE)
    }

    /// Creates the Valve-spec 256x128 incapacitated HUD background card (`s_panel_<codename>_incap.vtf`).
    pub fn create_vgui_incap_vtf(source_image_bytes: Option<&[u8]>) -> Vec<u8> {
        const W: usize = 256;
        const H: usize = 128;
        let mut canvas = vec![0u8; W * H * 4];

        fill_rounded_rect_gradient(
            &mut canvas,
            W,
            H,
            14,
            18,
            228,
            116,
            4.0,
            (76, 18, 20),
            (42, 10, 12),
            236,
            (124, 32, 36, 244),
        );

        draw_incap_right_accent(&mut canvas, W, H, 92, 22, 220, 58);

        fill_rounded_rect_gradient(
            &mut canvas,
            W,
            H,
            18,
            62,
            224,
            114,
            2.0,
            (9, 9, 12),
            (9, 9, 12),
            244,
            (58, 18, 20, 210),
        );

        for x in 20..=222 {
            blend_pixel(&mut canvas, W, H, x, 84, 118, 28, 32, 232);
        }

        const BUST_SIZE: usize = 62;
        let bust = prepare_character_portrait_square(source_image_bytes, BUST_SIZE, true, 5.0);
        composite_layer_over(
            &mut canvas,
            W,
            H,
            &bust,
            BUST_SIZE,
            BUST_SIZE,
            20,
            0,
            true,
        );

        encode_vgui_bgra_vtf(&canvas, W, H)
    }

    /// Creates a Valve-spec 256x256 1:1 square VGUI card for `s_panel_lobby_<codename>.vtf`
    /// and `select_<survivor>.vtf`.
    pub fn create_vgui_lobby_or_select_vtf(source_image_bytes: Option<&[u8]>) -> Vec<u8> {
        const SIZE: usize = 256;
        let mut canvas = vec![0u8; SIZE * SIZE * 4];

        fill_rounded_rect_gradient(
            &mut canvas,
            SIZE,
            SIZE,
            0,
            0,
            (SIZE - 1) as i32,
            (SIZE - 1) as i32,
            8.0,
            (32, 42, 56),
            (16, 22, 31),
            255,
            (54, 68, 86, 255),
        );

        fill_rounded_rect_gradient(
            &mut canvas,
            SIZE,
            SIZE,
            5,
            5,
            (SIZE - 6) as i32,
            (SIZE - 6) as i32,
            5.0,
            (26, 35, 48),
            (18, 24, 34),
            255,
            (72, 90, 112, 230),
        );

        const INSET: usize = 8;
        let portrait_size = SIZE - INSET * 2;
        let portrait =
            prepare_character_portrait_square(source_image_bytes, portrait_size, true, 4.0);
        composite_layer_over(
            &mut canvas,
            SIZE,
            SIZE,
            &portrait,
            portrait_size,
            portrait_size,
            INSET as i32,
            INSET as i32,
            false,
        );

        draw_rounded_rect_outline(
            &mut canvas,
            SIZE,
            SIZE,
            5,
            5,
            (SIZE - 6) as i32,
            (SIZE - 6) as i32,
            5.0,
            (76, 94, 118, 170),
        );

        encode_vgui_bgra_vtf(&canvas, SIZE, SIZE)
    }

    /// Creates a VGUI portrait VTF (BGRA8888, `CLAMP_S | CLAMP_T | NO_MIP | NO_LOD`),
    /// delegating standard L4D2 sizes (128x128 panel, 256x128 incap, 256x256 lobby/select)
    /// to their dedicated Valve-aligned card composers.
    pub fn create_vgui_portrait_vtf(
        source_image_bytes: Option<&[u8]>,
        width: usize,
        height: usize,
        grayscale_incap: bool,
    ) -> Vec<u8> {
        if grayscale_incap && width == 256 && height == 128 {
            return Self::create_vgui_incap_vtf(source_image_bytes);
        }
        if !grayscale_incap && width == 128 && height == 128 {
            return Self::create_vgui_panel_vtf(source_image_bytes);
        }
        if !grayscale_incap && width == 256 && height == 256 {
            return Self::create_vgui_lobby_or_select_vtf(source_image_bytes);
        }

        let mut rgba = match source_image_bytes {
            Some(bytes) if !bytes.is_empty() => load_and_crop_portrait_rgba(bytes, width, height)
                .unwrap_or_else(|_| create_default_placeholder_portrait_rgba(width, height)),
            _ => create_default_placeholder_portrait_rgba(width, height),
        };

        if grayscale_incap {
            for px in rgba.chunks_exact_mut(4) {
                let lum = 0.299 * px[0] as f32 + 0.587 * px[1] as f32 + 0.114 * px[2] as f32;
                px[0] = clamp_u8_round(px[0] as f32 * 0.92 + lum * 0.14 + 12.0);
                px[1] = clamp_u8_round(px[1] as f32 * 0.72 + lum * 0.08);
                px[2] = clamp_u8_round(px[2] as f32 * 0.72 + lum * 0.08);
            }
        }

        encode_vgui_bgra_vtf(&rgba, width, height)
    }

    /// Creates a standard Baseline RGB JPEG suitable for L4D2 `addonimage.jpg` at VPK root.
    pub fn create_addon_image_jpg(
        source_image_bytes: Option<&[u8]>,
        width: usize,
        height: usize,
        quality: u8,
    ) -> Vec<u8> {
        let rgba = match source_image_bytes {
            Some(bytes) if !bytes.is_empty() => load_and_crop_portrait_rgba(bytes, width, height)
                .unwrap_or_else(|_| create_default_placeholder_portrait_rgba(width, height)),
            _ => create_default_placeholder_portrait_rgba(width, height),
        };

        encode_rgba_to_addon_jpg(&rgba, width, height, quality)
    }

    /// Writes a complete Source Engine VTF v7.2 binary file (80-byte header + optional 16x16 DXT1
    /// low-res thumbnail + high-res mipmap chain ordered smallest to largest).
    #[allow(clippy::too_many_arguments)]
    pub fn write_vtf_72(
        top_level_rgba: &[u8],
        width: usize,
        height: usize,
        format: VtfImageFormat,
        flags: VtfFlags,
        generate_mipmaps: bool,
        reflectivity_r: f32,
        reflectivity_g: f32,
        reflectivity_b: f32,
    ) -> Vec<u8> {
        // Build mipmap pyramid from largest (index 0) to smallest (1x1)
        let mut mip_levels: Vec<(usize, usize, Vec<u8>)> =
            vec![(width, height, top_level_rgba.to_vec())];
        if generate_mipmaps {
            let mut cw = width;
            let mut ch = height;
            while cw > 1 || ch > 1 {
                let nw = (cw >> 1).max(1);
                let nh = (ch >> 1).max(1);
                let next_rgba = downsample_box_2x(&mip_levels.last().unwrap().2, cw, ch, nw, nh);
                mip_levels.push((nw, nh, next_rgba));
                cw = nw;
                ch = nh;
            }
        }

        // Low-res thumbnail (16x16 DXT1 if image >= 16x16 and mipmapped; skip for NoMip textures)
        let (low_res_w, low_res_h, low_res_fmt, low_res_bytes) =
            if width >= 16 && height >= 16 && !flags.contains(VtfFlags::NO_MIP) {
                let thumb_rgba = mip_levels
                    .iter()
                    .find(|(mw, mh, _)| *mw == 16 && *mh == 16)
                    .map(|(_, _, data)| data.as_slice());
                let encoded = match thumb_rgba {
                    Some(data) => DxtEncoder::encode_dxt1(data, 16, 16),
                    None => {
                        let fallback = downsample_nearest(top_level_rgba, width, height, 16, 16);
                        DxtEncoder::encode_dxt1(&fallback, 16, 16)
                    }
                };
                (16u8, 16u8, VtfImageFormat::Dxt1, encoded)
            } else {
                (0u8, 0u8, VtfImageFormat::None, Vec::new())
            };

        let mut out = Vec::with_capacity(Self::HEADER_SIZE_V72 + low_res_bytes.len() + width * height);

        // 80-byte VTF v7.2 header
        out.extend_from_slice(b"VTF\0"); // 0..3
        out.extend_from_slice(&7u32.to_le_bytes()); // 4..7 major version
        out.extend_from_slice(&2u32.to_le_bytes()); // 8..11 minor version
        out.extend_from_slice(&(Self::HEADER_SIZE_V72 as u32).to_le_bytes()); // 12..15 header size
        out.extend_from_slice(&(width as u16).to_le_bytes()); // 16..17
        out.extend_from_slice(&(height as u16).to_le_bytes()); // 18..19
        out.extend_from_slice(&flags.bits().to_le_bytes()); // 20..23
        out.extend_from_slice(&1u16.to_le_bytes()); // 24..25 frames
        out.extend_from_slice(&0u16.to_le_bytes()); // 26..27 firstFrame
        out.extend_from_slice(&0u32.to_le_bytes()); // 28..31 padding0
        out.extend_from_slice(&reflectivity_r.to_le_bytes()); // 32..35
        out.extend_from_slice(&reflectivity_g.to_le_bytes()); // 36..39
        out.extend_from_slice(&reflectivity_b.to_le_bytes()); // 40..43
        out.extend_from_slice(&0u32.to_le_bytes()); // 44..47 padding1
        out.extend_from_slice(&1.0f32.to_le_bytes()); // 48..51 bumpmapScale
        out.extend_from_slice(&(format as i32).to_le_bytes()); // 52..55 highResImageFormat
        out.push(mip_levels.len() as u8); // 56 mipmapCount
        out.extend_from_slice(&(low_res_fmt as i32).to_le_bytes()); // 57..60 lowResImageFormat
        out.push(low_res_w); // 61 lowResImageWidth
        out.push(low_res_h); // 62 lowResImageHeight
        out.extend_from_slice(&1u16.to_le_bytes()); // 63..64 depth (v7.2)
        out.extend_from_slice(&[0u8; 15]); // 65..79 pad to 80 bytes
        debug_assert_eq!(out.len(), Self::HEADER_SIZE_V72);

        // Low-res thumbnail first
        if !low_res_bytes.is_empty() {
            out.extend_from_slice(&low_res_bytes);
        }

        // High-res mipmaps from SMALLEST to LARGEST
        for (mw, mh, m_rgba) in mip_levels.iter().rev() {
            let encoded = match format {
                VtfImageFormat::Bgr888 => convert_rgba_to_bgr(m_rgba),
                VtfImageFormat::Bgra8888 => convert_rgba_to_bgra(m_rgba),
                VtfImageFormat::Dxt1 => DxtEncoder::encode_dxt1(m_rgba, *mw, *mh),
                VtfImageFormat::Dxt5 => DxtEncoder::encode_dxt5(m_rgba, *mw, *mh),
                VtfImageFormat::None => panic!("Unsupported VTF image format: None"),
            };
            out.extend_from_slice(&encoded);
        }

        out
    }

    /// Encodes an RGBA8888 pixel buffer into an uncompressed 32-bit top-left BGRA TGA file.
    pub fn encode_rgba_to_tga(rgba: &[u8], width: usize, height: usize) -> Vec<u8> {
        let mut tga = vec![0u8; 18 + width * height * 4];
        tga[2] = 2; // Uncompressed true-color
        tga[12] = (width & 0xFF) as u8;
        tga[13] = ((width >> 8) & 0xFF) as u8;
        tga[14] = (height & 0xFF) as u8;
        tga[15] = ((height >> 8) & 0xFF) as u8;
        tga[16] = 32; // 32 bpp BGRA
        tga[17] = 0x28; // Top-left origin + 8 alpha bits

        let pixel_bytes = (width * height * 4).min(rgba.len());
        let mut dst = 18;
        for px in rgba[..pixel_bytes].chunks_exact(4) {
            tga[dst] = px[2]; // B
            tga[dst + 1] = px[1]; // G
            tga[dst + 2] = px[0]; // R
            tga[dst + 3] = px[3]; // A
            dst += 4;
        }
        tga
    }

    /// Returns the nearest power of two up to 4096 (minimum 1).
    pub fn nearest_power_of_two(value: usize) -> usize {
        if value <= 1 {
            return 1;
        }
        let mut p = 1usize;
        while p * 2 <= value && p < 4096 {
            p <<= 1;
        }
        if p < 4096 && (value - p) > (p * 2 - value) {
            return p * 2;
        }
        p
    }
}

struct RgbaAnalysis {
    has_cutout_alpha: bool,
    is_soft_gradient_overlay: bool,
    opaque_ratio: f32,
    is_effectively_opaque: bool,
    has_any_transparent_pixel: bool,
    avg_r: f32,
    avg_g: f32,
    avg_b: f32,
}

fn analyze_rgba(rgba: &[u8], width: usize, height: usize) -> RgbaAnalysis {
    let total_pixels = (width * height).min(rgba.len() / 4);
    let mut sum_r = 0u64;
    let mut sum_g = 0u64;
    let mut sum_b = 0u64;
    let mut transparent_count = 0usize;
    let mut empty_under_20_count = 0usize;
    let mut empty_count = 0usize;
    let mut visible_count = 0usize;
    let mut mid_semi_count = 0usize;
    let mut solid_opaque_count = 0usize;

    for i in 0..total_pixels {
        let o = i * 4;
        let a = rgba[o + 3];
        sum_r += rgba[o] as u64;
        sum_g += rgba[o + 1] as u64;
        sum_b += rgba[o + 2] as u64;
        if a < 245 {
            transparent_count += 1;
        }
        if a < 20 {
            empty_under_20_count += 1;
        }
        if a < 10 {
            empty_count += 1;
        } else {
            visible_count += 1;
            if (20..=224).contains(&a) {
                mid_semi_count += 1;
            }
            if a >= 240 {
                solid_opaque_count += 1;
            }
        }
    }

    let empty_under_20_ratio = if total_pixels > 0 {
        empty_under_20_count as f32 / total_pixels as f32
    } else {
        0.0
    };
    let transparent_ratio = if total_pixels > 0 {
        transparent_count as f32 / total_pixels as f32
    } else {
        0.0
    };
    let has_any_transparent_pixel = transparent_count > 0;
    let is_effectively_opaque = empty_under_20_ratio < 0.0005 && transparent_ratio < 0.005;
    let has_cutout_alpha = !is_effectively_opaque && transparent_count > total_pixels / 2000;

    let visible_ratio = if total_pixels > 0 {
        visible_count as f32 / total_pixels as f32
    } else {
        0.0
    };
    let opaque_ratio = if total_pixels > 0 {
        solid_opaque_count as f32 / total_pixels as f32
    } else {
        1.0
    };
    let empty_ratio = if total_pixels > 0 {
        empty_count as f32 / total_pixels as f32
    } else {
        0.0
    };
    let mid_semi_of_visible = if visible_count > 0 {
        mid_semi_count as f32 / visible_count as f32
    } else {
        0.0
    };

    let is_soft_gradient_overlay = !is_effectively_opaque
        && visible_count >= 16
        && visible_ratio >= 0.0005
        && opaque_ratio < 0.25
        && ((empty_ratio >= 0.15 && mid_semi_of_visible >= 0.45)
            || (opaque_ratio < 0.05 && mid_semi_of_visible >= 0.70));

    let denom = (total_pixels as f64 * 255.0).max(1.0);
    RgbaAnalysis {
        has_cutout_alpha,
        is_soft_gradient_overlay,
        opaque_ratio,
        is_effectively_opaque,
        has_any_transparent_pixel,
        avg_r: (sum_r as f64 / denom) as f32,
        avg_g: (sum_g as f64 / denom) as f32,
        avg_b: (sum_b as f64 / denom) as f32,
    }
}

fn encode_vgui_bgra_vtf(rgba: &[u8], width: usize, height: usize) -> Vec<u8> {
    let analysis = analyze_rgba(rgba, width, height);
    VtfWriter::write_vtf_72(
        rgba,
        width,
        height,
        VtfImageFormat::Bgra8888,
        VtfFlags::CLAMP_S
            | VtfFlags::CLAMP_T
            | VtfFlags::NO_MIP
            | VtfFlags::NO_LOD
            | VtfFlags::EIGHT_BIT_ALPHA,
        false,
        analysis.avg_r,
        analysis.avg_g,
        analysis.avg_b,
    )
}

fn prepare_character_portrait_square(
    source_image_bytes: Option<&[u8]>,
    size: usize,
    apply_rounded_mask_if_opaque: bool,
    corner_radius: f32,
) -> Vec<u8> {
    let Some(bytes) = source_image_bytes.filter(|b| !b.is_empty()) else {
        return create_default_placeholder_portrait_rgba(size, size);
    };

    let mut square = match load_and_crop_portrait_rgba(bytes, size, size) {
        Ok(s) => s,
        Err(_) => return create_default_placeholder_portrait_rgba(size, size),
    };
    if apply_rounded_mask_if_opaque && !has_transparent_cutout_corners(&square, size, size) {
        apply_rounded_alpha_mask(&mut square, size, size, corner_radius);
    }
    square
}

fn load_and_crop_portrait_rgba(
    bytes: &[u8],
    width: usize,
    height: usize,
) -> Result<Vec<u8>, String> {
    let src = VtfWriter::decode_to_rgba(bytes)?;
    let target_aspect = width as f32 / height.max(1) as f32;
    let src_aspect = src.width as f32 / src.height.max(1) as f32;

    let mut crop_x = 0usize;
    let crop_y = 0usize;
    let mut crop_w = src.width;
    let mut crop_h = src.height;

    if src_aspect > target_aspect {
        crop_w = ((src.height as f32 * target_aspect).round() as usize)
            .max(1)
            .min(src.width);
        crop_x = (src.width - crop_w) / 2;
    } else if src_aspect < target_aspect {
        crop_h = ((src.width as f32 / target_aspect).round() as usize)
            .max(1)
            .min(src.height);
        // Anchor to top so character face stays centered
    }

    let mut cropped = vec![0u8; crop_w * crop_h * 4];
    for y in 0..crop_h {
        let sy = (crop_y + y).min(src.height - 1);
        let src_start = (sy * src.width + crop_x) * 4;
        let dst_start = y * crop_w * 4;
        cropped[dst_start..dst_start + crop_w * 4]
            .copy_from_slice(&src.rgba_bytes[src_start..src_start + crop_w * 4]);
    }

    if crop_w == width && crop_h == height {
        Ok(cropped)
    } else {
        Ok(resize_rgba(&cropped, crop_w, crop_h, width, height))
    }
}

fn resize_rgba(src: &[u8], sw: usize, sh: usize, dw: usize, dh: usize) -> Vec<u8> {
    let mut dst = vec![0u8; dw * dh * 4];
    if sw == 0 || sh == 0 || dw == 0 || dh == 0 || src.len() < sw * sh * 4 {
        return dst;
    }

    let scale_x = sw as f32 / dw as f32;
    let scale_y = sh as f32 / dh as f32;

    if scale_x >= 1.5 || scale_y >= 1.5 {
        for y in 0..dh {
            let y0 = y as f32 * scale_y;
            let y1 = ((y + 1) as f32 * scale_y).min(sh as f32);
            let iy0 = (y0.floor() as usize).min(sh - 1);
            let iy1 = (y1.ceil() as usize).clamp(iy0 + 1, sh);

            for x in 0..dw {
                let x0 = x as f32 * scale_x;
                let x1 = ((x + 1) as f32 * scale_x).min(sw as f32);
                let ix0 = (x0.floor() as usize).min(sw - 1);
                let ix1 = (x1.ceil() as usize).clamp(ix0 + 1, sw);

                let mut r_w = 0.0f32;
                let mut g_w = 0.0f32;
                let mut b_w = 0.0f32;
                let mut wa_sum = 0.0f32;
                let mut r_raw = 0.0f32;
                let mut g_raw = 0.0f32;
                let mut b_raw = 0.0f32;
                let mut a_sum = 0.0f32;
                let mut w_sum = 0.0f32;

                for sy in iy0..iy1 {
                    let mut wy = y1.min((sy + 1) as f32) - y0.max(sy as f32);
                    if wy <= 0.0 {
                        wy = 1.0;
                    }
                    let row = sy * sw;
                    for sx in ix0..ix1 {
                        let mut wx = x1.min((sx + 1) as f32) - x0.max(sx as f32);
                        if wx <= 0.0 {
                            wx = 1.0;
                        }
                        let w = wx * wy;
                        let o = (row + sx) * 4;
                        let a_val = src[o + 3] as f32;
                        let wa = w * a_val;
                        r_w += src[o] as f32 * wa;
                        g_w += src[o + 1] as f32 * wa;
                        b_w += src[o + 2] as f32 * wa;
                        wa_sum += wa;

                        r_raw += src[o] as f32 * w;
                        g_raw += src[o + 1] as f32 * w;
                        b_raw += src[o + 2] as f32 * w;
                        a_sum += a_val * w;
                        w_sum += w;
                    }
                }

                let inv_w = if w_sum > 1e-6 { 1.0 / w_sum } else { 1.0 };
                let dst_o = (y * dw + x) * 4;
                if wa_sum > 1e-4 {
                    let inv_wa = 1.0 / wa_sum;
                    dst[dst_o] = clamp_u8_round(r_w * inv_wa);
                    dst[dst_o + 1] = clamp_u8_round(g_w * inv_wa);
                    dst[dst_o + 2] = clamp_u8_round(b_w * inv_wa);
                } else {
                    dst[dst_o] = clamp_u8_round(r_raw * inv_w);
                    dst[dst_o + 1] = clamp_u8_round(g_raw * inv_w);
                    dst[dst_o + 2] = clamp_u8_round(b_raw * inv_w);
                }
                dst[dst_o + 3] = clamp_u8_round(a_sum * inv_w);
            }
        }
        return dst;
    }

    for y in 0..dh {
        let fy = (y as f32 + 0.5) * scale_y - 0.5;
        let y0 = (fy.floor() as i32).clamp(0, sh as i32 - 1) as usize;
        let y1 = (y0 + 1).min(sh - 1);
        let ty = (fy - y0 as f32).clamp(0.0, 1.0);

        for x in 0..dw {
            let fx = (x as f32 + 0.5) * scale_x - 0.5;
            let x0 = (fx.floor() as i32).clamp(0, sw as i32 - 1) as usize;
            let x1 = (x0 + 1).min(sw - 1);
            let tx = (fx - x0 as f32).clamp(0.0, 1.0);

            let p00 = (y0 * sw + x0) * 4;
            let p10 = (y0 * sw + x1) * 4;
            let p01 = (y1 * sw + x0) * 4;
            let p11 = (y1 * sw + x1) * 4;
            let dst_o = (y * dw + x) * 4;

            let w00 = (1.0 - tx) * (1.0 - ty);
            let w10 = tx * (1.0 - ty);
            let w01 = (1.0 - tx) * ty;
            let w11 = tx * ty;

            let a00 = src[p00 + 3] as f32;
            let a10 = src[p10 + 3] as f32;
            let a01 = src[p01 + 3] as f32;
            let a11 = src[p11 + 3] as f32;
            let alpha_out = w00 * a00 + w10 * a10 + w01 * a01 + w11 * a11;

            if alpha_out > 1e-4 {
                let inv_wa = 1.0 / alpha_out;
                for c in 0..3 {
                    let val = (src[p00 + c] as f32 * w00 * a00
                        + src[p10 + c] as f32 * w10 * a10
                        + src[p01 + c] as f32 * w01 * a01
                        + src[p11 + c] as f32 * w11 * a11)
                        * inv_wa;
                    dst[dst_o + c] = clamp_u8_round(val);
                }
            } else {
                for c in 0..3 {
                    let val = src[p00 + c] as f32 * w00
                        + src[p10 + c] as f32 * w10
                        + src[p01 + c] as f32 * w01
                        + src[p11 + c] as f32 * w11;
                    dst[dst_o + c] = clamp_u8_round(val);
                }
            }
            dst[dst_o + 3] = clamp_u8_round(alpha_out);
        }
    }

    dst
}

fn convert_rgba_to_bgr(rgba: &[u8]) -> Vec<u8> {
    let pixels = rgba.len() / 4;
    let mut bgr = vec![0u8; pixels * 3];
    for i in 0..pixels {
        let si = i * 4;
        let di = i * 3;
        bgr[di] = rgba[si + 2];
        bgr[di + 1] = rgba[si + 1];
        bgr[di + 2] = rgba[si];
    }
    bgr
}

fn convert_rgba_to_bgra(rgba: &[u8]) -> Vec<u8> {
    let mut bgra = vec![0u8; rgba.len()];
    for (src, dst) in rgba.chunks_exact(4).zip(bgra.chunks_exact_mut(4)) {
        dst[0] = src[2];
        dst[1] = src[1];
        dst[2] = src[0];
        dst[3] = src[3];
    }
    bgra
}

fn downsample_box_2x(src: &[u8], sw: usize, sh: usize, dw: usize, dh: usize) -> Vec<u8> {
    let mut dst = vec![0u8; dw * dh * 4];
    for y in 0..dh {
        let sy0 = (y * 2).min(sh - 1);
        let sy1 = (sy0 + 1).min(sh - 1);
        for x in 0..dw {
            let sx0 = (x * 2).min(sw - 1);
            let sx1 = (sx0 + 1).min(sw - 1);

            let p00 = (sy0 * sw + sx0) * 4;
            let p10 = (sy0 * sw + sx1) * 4;
            let p01 = (sy1 * sw + sx0) * 4;
            let p11 = (sy1 * sw + sx1) * 4;
            let o = (y * dw + x) * 4;

            let a00 = src[p00 + 3] as i32;
            let a10 = src[p10 + 3] as i32;
            let a01 = src[p01 + 3] as i32;
            let a11 = src[p11 + 3] as i32;
            let a_sum = a00 + a10 + a01 + a11;

            if a_sum > 0 {
                let half = a_sum >> 1;
                for c in 0..3 {
                    let weighted = src[p00 + c] as i32 * a00
                        + src[p10 + c] as i32 * a10
                        + src[p01 + c] as i32 * a01
                        + src[p11 + c] as i32 * a11;
                    dst[o + c] = ((weighted + half) / a_sum).clamp(0, 255) as u8;
                }
            } else {
                for c in 0..3 {
                    let sum = src[p00 + c] as i32
                        + src[p10 + c] as i32
                        + src[p01 + c] as i32
                        + src[p11 + c] as i32;
                    dst[o + c] = ((sum + 2) >> 2) as u8;
                }
            }
            dst[o + 3] = ((a_sum + 2) >> 2) as u8;
        }
    }
    dst
}

fn downsample_nearest(src: &[u8], sw: usize, sh: usize, dw: usize, dh: usize) -> Vec<u8> {
    let mut dst = vec![0u8; dw * dh * 4];
    for y in 0..dh {
        let sy = y * sh / dh;
        for x in 0..dw {
            let sx = x * sw / dw;
            let s = (sy * sw + sx) * 4;
            let d = (y * dw + x) * 4;
            dst[d..d + 4].copy_from_slice(&src[s..s + 4]);
        }
    }
    dst
}

fn try_decode_uncompressed_tga(bytes: &[u8]) -> Option<DecodedRgbaImage> {
    if bytes.len() < 18 {
        return None;
    }
    let id_len = bytes[0] as usize;
    let color_map_type = bytes[1];
    let image_type = bytes[2];
    if color_map_type != 0 || image_type != 2 {
        return None;
    }
    let width = u16::from_le_bytes([bytes[12], bytes[13]]) as usize;
    let height = u16::from_le_bytes([bytes[14], bytes[15]]) as usize;
    let bpp = bytes[16];
    let descriptor = bytes[17];
    if width == 0 || height == 0 || (bpp != 24 && bpp != 32) {
        return None;
    }
    let bytes_per_pixel = (bpp / 8) as usize;
    let pixel_offset = 18 + id_len;
    let needed = pixel_offset.checked_add(width.checked_mul(height)?.checked_mul(bytes_per_pixel)?)?;
    if bytes.len() < needed {
        return None;
    }

    let top_origin = (descriptor & 0x20) != 0;
    let mut rgba = vec![0u8; width * height * 4];
    for y in 0..height {
        let src_y = if top_origin { y } else { height - 1 - y };
        for x in 0..width {
            let s = pixel_offset + (src_y * width + x) * bytes_per_pixel;
            let d = (y * width + x) * 4;
            rgba[d] = bytes[s + 2]; // R
            rgba[d + 1] = bytes[s + 1]; // G
            rgba[d + 2] = bytes[s]; // B
            rgba[d + 3] = if bytes_per_pixel == 4 {
                bytes[s + 3]
            } else {
                255
            };
        }
    }

    Some(DecodedRgbaImage {
        rgba_bytes: rgba,
        width,
        height,
    })
}

// ---------------------------------------------------------------------------
// Shared VGUI portrait pixel helpers (pub(crate) for `vgui_portrait.rs`)
// ---------------------------------------------------------------------------

#[inline]
pub(crate) fn clamp_u8_round(v: f32) -> u8 {
    v.round().clamp(0.0, 255.0) as u8
}

pub(crate) fn encode_rgba_to_addon_jpg(
    rgba: &[u8],
    width: usize,
    height: usize,
    quality: u8,
) -> Vec<u8> {
    let mut rgb = vec![0u8; width * height * 3];
    const BG_R: f32 = 24.0;
    const BG_G: f32 = 28.0;
    const BG_B: f32 = 38.0;

    for (src, dst) in rgba.chunks_exact(4).zip(rgb.chunks_exact_mut(3)) {
        let a = src[3] as f32 / 255.0;
        let inv_a = 1.0 - a;
        dst[0] = clamp_u8_round(src[0] as f32 * a + BG_R * inv_a);
        dst[1] = clamp_u8_round(src[1] as f32 * a + BG_G * inv_a);
        dst[2] = clamp_u8_round(src[2] as f32 * a + BG_B * inv_a);
    }

    let mut out = Vec::new();
    let mut encoder = JpegEncoder::new_with_quality(&mut out, quality.clamp(50, 98));
    let _ = encoder.encode(&rgb, width as u32, height as u32, ExtendedColorType::Rgb8);
    out
}

pub(crate) fn has_transparent_cutout_corners(rgba: &[u8], width: usize, height: usize) -> bool {
    if width <= 2 || height <= 2 || rgba.len() < width * height * 4 {
        return false;
    }
    let mut transparent_corners = 0;
    if rgba[3] < 200 {
        transparent_corners += 1;
    }
    if rgba[(width - 1) * 4 + 3] < 200 {
        transparent_corners += 1;
    }
    if rgba[((height - 1) * width) * 4 + 3] < 200 {
        transparent_corners += 1;
    }
    if rgba[((height - 1) * width + (width - 1)) * 4 + 3] < 200 {
        transparent_corners += 1;
    }
    transparent_corners >= 2
}

pub(crate) fn apply_rounded_alpha_mask(rgba: &mut [u8], width: usize, height: usize, radius: f32) {
    if radius <= 0.5 || width == 0 || height == 0 {
        return;
    }
    let x1 = (width - 1) as i32;
    let y1 = (height - 1) as i32;
    for y in 0..height {
        for x in 0..width {
            let cov = compute_rounded_rect_coverage(x as i32, y as i32, 0, 0, x1, y1, radius);
            if cov >= 0.999 {
                continue;
            }
            let o = (y * width + x) * 4;
            rgba[o + 3] = clamp_u8_round(rgba[o + 3] as f32 * cov);
        }
    }
}

pub(crate) fn compute_rounded_rect_coverage(
    x: i32,
    y: i32,
    x0: i32,
    y0: i32,
    x1: i32,
    y1: i32,
    radius: f32,
) -> f32 {
    if x < x0 || x > x1 || y < y0 || y > y1 {
        return 0.0;
    }
    let r = radius.min(((x1 - x0) as f32 * 0.5).min((y1 - y0) as f32 * 0.5));
    if r <= 0.5 {
        return 1.0;
    }

    let xf = x as f32;
    let yf = y as f32;
    let x0f = x0 as f32;
    let y0f = y0 as f32;
    let x1f = x1 as f32;
    let y1f = y1 as f32;

    let dx = if xf < x0f + r {
        (x0f + r) - xf
    } else if xf > x1f - r {
        xf - (x1f - r)
    } else {
        0.0
    };

    let dy = if yf < y0f + r {
        (y0f + r) - yf
    } else if yf > y1f - r {
        yf - (y1f - r)
    } else {
        0.0
    };

    if dx == 0.0 || dy == 0.0 {
        return 1.0;
    }
    let dist = (dx * dx + dy * dy).sqrt();
    (r + 0.5 - dist).clamp(0.0, 1.0)
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn fill_rounded_rect_gradient(
    canvas: &mut [u8],
    w: usize,
    h: usize,
    x0: i32,
    y0: i32,
    x1: i32,
    y1: i32,
    radius: f32,
    top_rgb: (u8, u8, u8),
    bot_rgb: (u8, u8, u8),
    alpha: u8,
    border_rgba: (u8, u8, u8, u8),
) {
    let x_min = x0.max(0);
    let x_max = x1.min(w as i32 - 1);
    let y_min = y0.max(0);
    let y_max = y1.min(h as i32 - 1);
    let span_y = ((y1 - y0) as f32).max(1.0);

    for y in y_min..=y_max {
        let t = ((y - y0) as f32 / span_y).clamp(0.0, 1.0);
        let fill_r = clamp_u8_round(top_rgb.0 as f32 + (bot_rgb.0 as f32 - top_rgb.0 as f32) * t);
        let fill_g = clamp_u8_round(top_rgb.1 as f32 + (bot_rgb.1 as f32 - top_rgb.1 as f32) * t);
        let fill_b = clamp_u8_round(top_rgb.2 as f32 + (bot_rgb.2 as f32 - top_rgb.2 as f32) * t);

        for x in x_min..=x_max {
            let outer_cov = compute_rounded_rect_coverage(x, y, x0, y0, x1, y1, radius);
            if outer_cov <= 0.001 {
                continue;
            }
            let inner_cov = compute_rounded_rect_coverage(
                x,
                y,
                x0 + 1,
                y0 + 1,
                x1 - 1,
                y1 - 1,
                (radius - 1.0).max(0.0),
            );
            let border_mix = (outer_cov - inner_cov).clamp(0.0, 1.0);

            let pr = clamp_u8_round(
                fill_r as f32 * (1.0 - border_mix) + border_rgba.0 as f32 * border_mix,
            );
            let pg = clamp_u8_round(
                fill_g as f32 * (1.0 - border_mix) + border_rgba.1 as f32 * border_mix,
            );
            let pb = clamp_u8_round(
                fill_b as f32 * (1.0 - border_mix) + border_rgba.2 as f32 * border_mix,
            );
            let pa = clamp_u8_round(
                (alpha as f32 * (1.0 - border_mix) + border_rgba.3 as f32 * border_mix) * outer_cov,
            );
            blend_pixel(canvas, w, h, x, y, pr, pg, pb, pa);
        }
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn draw_rounded_rect_outline(
    canvas: &mut [u8],
    w: usize,
    h: usize,
    x0: i32,
    y0: i32,
    x1: i32,
    y1: i32,
    radius: f32,
    rgba: (u8, u8, u8, u8),
) {
    let x_min = x0.max(0);
    let x_max = x1.min(w as i32 - 1);
    let y_min = y0.max(0);
    let y_max = y1.min(h as i32 - 1);

    for y in y_min..=y_max {
        for x in x_min..=x_max {
            let outer_cov = compute_rounded_rect_coverage(x, y, x0, y0, x1, y1, radius);
            if outer_cov <= 0.001 {
                continue;
            }
            let inner_cov = compute_rounded_rect_coverage(
                x,
                y,
                x0 + 1,
                y0 + 1,
                x1 - 1,
                y1 - 1,
                (radius - 1.0).max(0.0),
            );
            let edge = (outer_cov - inner_cov).clamp(0.0, 1.0);
            if edge > 0.02 {
                blend_pixel(
                    canvas,
                    w,
                    h,
                    x,
                    y,
                    rgba.0,
                    rgba.1,
                    rgba.2,
                    clamp_u8_round(rgba.3 as f32 * edge),
                );
            }
        }
    }
}

pub(crate) fn draw_incap_right_accent(
    canvas: &mut [u8],
    w: usize,
    h: usize,
    x0: i32,
    y0: i32,
    x1: i32,
    y1: i32,
) {
    // Subtle dark crimson diagonal hatch inside the upper-right banner area
    for y in y0..=y1 {
        for x in x0..=x1 {
            let diag = (x + y).rem_euclid(10);
            if diag == 0 || diag == 1 {
                blend_pixel(canvas, w, h, x, y, 108, 24, 28, 42);
            }
        }
    }

    // Clean tactical ECG heartbeat pulse trace
    let base_y = (y0 + y1) / 2 + 1;
    let mut prev_y = base_y;
    for x in (x0 + 4)..=(x1 - 4) {
        let rel = x - (x0 + 4);
        let cur_y = match rel {
            28..=31 => base_y - (rel - 27),
            32..=35 => base_y - (36 - rel),
            44..=46 => base_y + (rel - 43) * 2,
            47..=50 => base_y + 6 - (rel - 46) * 5,
            51..=54 => base_y - 14 + (rel - 50) * 6,
            55..=58 => base_y + 10 - (rel - 54) * 2,
            68..=73 => {
                base_y - (3.0 * ((rel - 68) as f32 / 5.0 * std::f32::consts::PI).sin()).round() as i32
            }
            _ => base_y,
        };

        let y_lo = prev_y.min(cur_y);
        let y_hi = prev_y.max(cur_y);
        for py in y_lo..=y_hi {
            blend_pixel(canvas, w, h, x, py, 168, 44, 48, 165);
        }
        prev_y = cur_y;
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn composite_layer_over(
    dst: &mut [u8],
    dst_w: usize,
    dst_h: usize,
    src: &[u8],
    src_w: usize,
    src_h: usize,
    dst_x: i32,
    dst_y: i32,
    injured_tint: bool,
) {
    for sy in 0..src_h {
        let dy = dst_y + sy as i32;
        if dy < 0 || dy >= dst_h as i32 {
            continue;
        }
        for sx in 0..src_w {
            let dx = dst_x + sx as i32;
            if dx < 0 || dx >= dst_w as i32 {
                continue;
            }
            let so = (sy * src_w + sx) * 4;
            let sa = src[so + 3];
            if sa == 0 {
                continue;
            }

            let mut sr = src[so];
            let mut sg = src[so + 1];
            let mut sb = src[so + 2];
            if injured_tint {
                // Natural high-contrast monochrome desaturation for incapacitated portraits
                // over the crimson HUD alert card, preserving native L4D2 readability.
                let lum = 0.2126 * sr as f32 + 0.7152 * sg as f32 + 0.0722 * sb as f32;
                let contrasted = (((lum / 255.0) - 0.5) * 1.18 + 0.52).clamp(0.0, 1.0) * 255.0;
                let gray = clamp_u8_round(contrasted);
                sr = gray;
                sg = gray;
                sb = gray;
            }

            blend_pixel(dst, dst_w, dst_h, dx, dy, sr, sg, sb, sa);
        }
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn blend_pixel(
    canvas: &mut [u8],
    w: usize,
    h: usize,
    x: i32,
    y: i32,
    sr: u8,
    sg: u8,
    sb: u8,
    sa: u8,
) {
    if x < 0 || x >= w as i32 || y < 0 || y >= h as i32 || sa == 0 {
        return;
    }
    let o = (y as usize * w + x as usize) * 4;
    let a_src = sa as f32 / 255.0;
    let a_dst = canvas[o + 3] as f32 / 255.0;
    let out_a = a_src + a_dst * (1.0 - a_src);
    if out_a <= 1e-5 {
        canvas[o..o + 4].fill(0);
        return;
    }

    let r = (sr as f32 * a_src + canvas[o] as f32 * a_dst * (1.0 - a_src)) / out_a;
    let g = (sg as f32 * a_src + canvas[o + 1] as f32 * a_dst * (1.0 - a_src)) / out_a;
    let b = (sb as f32 * a_src + canvas[o + 2] as f32 * a_dst * (1.0 - a_src)) / out_a;
    canvas[o] = clamp_u8_round(r);
    canvas[o + 1] = clamp_u8_round(g);
    canvas[o + 2] = clamp_u8_round(b);
    canvas[o + 3] = clamp_u8_round(out_a * 255.0);
}

pub(crate) fn create_default_placeholder_portrait_rgba(width: usize, height: usize) -> Vec<u8> {
    let mut rgba = vec![0u8; width * height * 4];
    let denom = height.saturating_sub(1).max(1) as f32;
    for y in 0..height {
        let t = y as f32 / denom;
        let r = (42 + (26.0 * (1.0 - t)) as i32) as u8;
        let g = (48 + (32.0 * (1.0 - t)) as i32) as u8;
        let b = (66 + (44.0 * (1.0 - t)) as i32) as u8;
        for x in 0..width {
            let o = (y * width + x) * 4;
            rgba[o] = r;
            rgba[o + 1] = g;
            rgba[o + 2] = b;
            rgba[o + 3] = 255;
        }
    }
    rgba
}

#[cfg(test)]
mod tests {
    use super::*;

    fn read_u16_le(buf: &[u8], off: usize) -> u16 {
        u16::from_le_bytes([buf[off], buf[off + 1]])
    }
    fn read_u32_le(buf: &[u8], off: usize) -> u32 {
        u32::from_le_bytes([buf[off], buf[off + 1], buf[off + 2], buf[off + 3]])
    }
    fn read_i32_le(buf: &[u8], off: usize) -> i32 {
        i32::from_le_bytes([buf[off], buf[off + 1], buf[off + 2], buf[off + 3]])
    }

    #[test]
    fn nearest_power_of_two_matches_spec() {
        assert_eq!(VtfWriter::nearest_power_of_two(0), 1);
        assert_eq!(VtfWriter::nearest_power_of_two(1), 1);
        assert_eq!(VtfWriter::nearest_power_of_two(12), 8); // tie: (12-8)==(16-12), stays 8
        assert_eq!(VtfWriter::nearest_power_of_two(13), 16);
        assert_eq!(VtfWriter::nearest_power_of_two(1024), 1024);
        assert_eq!(VtfWriter::nearest_power_of_two(8000), 4096);
    }

    #[test]
    fn vtf_v72_header_and_mipmap_chain_sizes_are_exact() {
        // 32x32 opaque image -> DXT1 with 6 mip levels (32,16,8,4,2,1) + 16x16 DXT1 low-res thumb
        let mut rgba = vec![200u8; 32 * 32 * 4];
        for px in rgba.chunks_exact_mut(4) {
            px[3] = 255;
        }
        let res = VtfWriter::encode_rgba(&rgba, 32, 32, &VtfEncodeOptions::default());
        assert_eq!(res.width, 32);
        assert_eq!(res.height, 32);
        assert_eq!(res.format, VtfImageFormat::Dxt1);
        assert!(!res.has_alpha_cutout);
        assert!(res.is_effectively_opaque);

        let b = &res.vtf_bytes;
        assert_eq!(&b[0..4], b"VTF\0");
        assert_eq!(read_u32_le(b, 4), 7);
        assert_eq!(read_u32_le(b, 8), 2);
        assert_eq!(read_u32_le(b, 12), 80);
        assert_eq!(read_u16_le(b, 16), 32);
        assert_eq!(read_u16_le(b, 18), 32);
        assert_eq!(read_i32_le(b, 52), VtfImageFormat::Dxt1 as i32);
        assert_eq!(b[56], 6); // 32,16,8,4,2,1
        assert_eq!(read_i32_le(b, 57), VtfImageFormat::Dxt1 as i32);
        assert_eq!(b[61], 16);
        assert_eq!(b[62], 16);
        assert_eq!(read_u16_le(b, 63), 1);

        // Low-res 16x16 DXT1 = 4*4*8 = 128 bytes
        // Mips: 1x1(8) + 2x2(8) + 4x4(8) + 8x8(32) + 16x16(128) + 32x32(512) = 696 bytes
        assert_eq!(b.len(), 80 + 128 + 696);
    }

    #[test]
    fn cutout_alpha_triggers_dxt5_and_bleed_padding() {
        // 16x16 image: left half bright red opaque, right half black transparent
        let mut rgba = vec![0u8; 16 * 16 * 4];
        for y in 0..16 {
            for x in 0..8 {
                let o = (y * 16 + x) * 4;
                rgba[o] = 240;
                rgba[o + 1] = 20;
                rgba[o + 2] = 30;
                rgba[o + 3] = 255;
            }
        }

        let padded = VtfWriter::pad_cutout_transparent_rgb(&rgba, 16, 16, 16, 4);
        // Pixel at (8, 8) was (0,0,0,0) -> after dilation should get red RGB with alpha still 0
        let edge = (8 * 16 + 8) * 4;
        assert_eq!(padded[edge], 240);
        assert_eq!(padded[edge + 1], 20);
        assert_eq!(padded[edge + 2], 30);
        assert_eq!(padded[edge + 3], 0);

        let res = VtfWriter::encode_rgba(&rgba, 16, 16, &VtfEncodeOptions::default());
        assert_eq!(res.format, VtfImageFormat::Dxt5);
        assert!(res.has_alpha_cutout);
        let flags = VtfFlags(read_u32_le(&res.vtf_bytes, 20));
        assert!(flags.contains(VtfFlags::EIGHT_BIT_ALPHA));
    }

    #[test]
    fn highlight_roll_off_preserves_midtones_and_compresses_whites() {
        let input = vec![
            100, 120, 150, 255, // max <= 153 -> untouched
            255, 255, 255, 180, // white -> rolled off around 195, alpha preserved
        ];
        let out = VtfWriter::apply_highlight_roll_off_rgba(&input);
        assert_eq!(&out[0..4], &[100, 120, 150, 255]);
        assert!((190..=200).contains(&out[4]));
        assert_eq!(out[4], out[5]);
        assert_eq!(out[5], out[6]);
        assert_eq!(out[7], 180);
    }

    #[test]
    fn builtin_lightwarp_and_flat_normal_vtfs_are_valid() {
        let flat_normal = VtfWriter::create_flat_normal_vtf();
        assert_eq!(&flat_normal[0..4], b"VTF\0");
        assert_eq!(read_u16_le(&flat_normal, 16), 4);
        assert_eq!(read_u16_le(&flat_normal, 18), 4);
        assert_eq!(read_i32_le(&flat_normal, 52), VtfImageFormat::Bgr888 as i32);
        assert_eq!(flat_normal.len(), 80 + 4 * 4 * 3);
        // First pixel BGR = (255, 128, 128)
        assert_eq!(&flat_normal[80..83], &[255, 128, 128]);

        let anime_lw = VtfWriter::create_anime_lightwarp_vtf();
        assert_eq!(&anime_lw[0..4], b"VTF\0");
        assert_eq!(read_u16_le(&anime_lw, 16), 256);
        assert_eq!(read_u16_le(&anime_lw, 18), 1);
        assert_eq!(anime_lw.len(), 80 + 256 * 3);
        // Shadow floor at x=0: RGB(58, 56, 60) -> BGR(60, 56, 58)
        assert_eq!(&anime_lw[80..83], &[60, 56, 58]);
        // Peak at x=255: RGB(66, 65, 64) -> BGR(64, 65, 66)
        assert_eq!(&anime_lw[80 + 255 * 3..80 + 256 * 3], &[64, 65, 66]);

        let flat_lw = VtfWriter::create_flat_lightwarp_vtf();
        assert_eq!(flat_lw.len(), 80 + 256 * 3);
        assert_eq!(&flat_lw[80..83], &[124, 124, 124]);
    }

    #[test]
    fn tga_roundtrip_and_addon_jpg_magic() {
        let rgba = vec![
            255, 0, 0, 255, 0, 255, 0, 255,
            0, 0, 255, 255, 255, 255, 0, 128,
        ];
        let tga = VtfWriter::encode_rgba_to_tga(&rgba, 2, 2);
        let decoded = VtfWriter::decode_to_rgba(&tga).expect("tga decode");
        assert_eq!(decoded.width, 2);
        assert_eq!(decoded.height, 2);
        assert_eq!(decoded.rgba_bytes, rgba);

        let jpg = VtfWriter::create_addon_image_jpg(Some(&tga), 64, 64, 90);
        assert!(jpg.len() > 100);
        assert_eq!(&jpg[0..2], &[0xFF, 0xD8]); // JPEG SOI
    }
}
