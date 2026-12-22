//! Unified WYSIWYG compositor for all 4 L4D2 survivor VGUI portrait slots:
//! - `s_panel_*` (128x128 BGRA8888)
//! - `s_panel_*_incap` (256x128 BGRA8888 with transparent margin, crimson card & ECG trace)
//! - `s_panel_lobby_*` (256x256 BGRA8888)
//! - `select_*` (256x256 BGRA8888 with bottom vignette)
//! Plus `addonimage.jpg` (256x256 Baseline RGB JPEG).

use crate::formats::vtf_writer::{
    apply_rounded_alpha_mask, blend_pixel, clamp_u8_round, composite_layer_over,
    compute_rounded_rect_coverage, create_default_placeholder_portrait_rgba,
    draw_incap_right_accent, draw_rounded_rect_outline, encode_rgba_to_addon_jpg,
    fill_rounded_rect_gradient, has_transparent_cutout_corners, DecodedRgbaImage, VtfFlags,
    VtfImageFormat, VtfWriter,
};
use crate::models::{PortraitBackgroundPreset, VguiPortraitSettings};

/// Live-preview RGBA8888 buffers for all 4 L4D2 survivor VGUI slots at their true in-game resolutions.
#[derive(Debug, Clone)]
pub struct VguiPortraitSlotRgbaSet {
    pub panel_rgba: Vec<u8>,
    pub incap_rgba: Vec<u8>,
    pub lobby_rgba: Vec<u8>,
    pub select_rgba: Vec<u8>,
}

/// Compiled VTF v7.2 + `addonimage.jpg` payloads ready to write into an L4D2 VPK.
#[derive(Debug, Clone)]
pub struct VguiPortraitEncodedSet {
    pub panel_vtf: Vec<u8>,
    pub incap_vtf: Vec<u8>,
    pub lobby_vtf: Vec<u8>,
    pub select_vtf: Vec<u8>,
    pub addon_image_jpg: Vec<u8>,
}

/// Unified compositor for all 4 L4D2 survivor VGUI portraits and `addonimage.jpg`.
pub struct VguiPortraitComposer;

impl VguiPortraitComposer {
    pub const PANEL_SIZE: usize = 128;
    pub const INCAP_WIDTH: usize = 256;
    pub const INCAP_HEIGHT: usize = 128;
    pub const LOBBY_SIZE: usize = 256;
    pub const SELECT_SIZE: usize = 256;

    /// Composes all 4 L4D2 VGUI slots as RGBA8888 buffers using the supplied main/incap source images
    /// and `VguiPortraitSettings`.
    pub fn compose_all_four_slots(
        main_source_bytes: Option<&[u8]>,
        incap_source_bytes: Option<&[u8]>,
        settings: Option<&VguiPortraitSettings>,
    ) -> VguiPortraitSlotRgbaSet {
        Self::compose_all_four_slots_with_overrides(
            main_source_bytes,
            None,
            incap_source_bytes,
            settings,
        )
    }

    /// Composes all 4 L4D2 VGUI slots with optional independent HUD panel (`s_panel_*`) and
    /// incapacitated (`s_panel_*_incap`) source image overrides.
    pub fn compose_all_four_slots_with_overrides(
        main_source_bytes: Option<&[u8]>,
        panel_source_bytes: Option<&[u8]>,
        incap_source_bytes: Option<&[u8]>,
        settings: Option<&VguiPortraitSettings>,
    ) -> VguiPortraitSlotRgbaSet {
        let default_cfg = VguiPortraitSettings::default();
        let cfg = settings.unwrap_or(&default_cfg);
        let zoom = cfg.zoom.clamp(0.5, 3.0);
        let pan_x = cfg.pan_x.clamp(-1.0, 1.0);
        let pan_y = cfg.pan_y.clamp(-1.0, 1.0);

        let main_decoded = try_decode(main_source_bytes);
        let panel_decoded = if cfg.use_custom_panel_image {
            try_decode(panel_source_bytes)
        } else {
            None
        };
        let incap_decoded = if cfg.use_custom_incap_image {
            try_decode(incap_source_bytes)
        } else {
            None
        };

        let panel_rgba = compose_panel_rgba(
            panel_decoded.as_ref().or(main_decoded.as_ref()),
            cfg,
            zoom,
            pan_x,
            pan_y,
        );
        let incap_rgba = compose_incap_rgba(
            incap_decoded.as_ref().or(main_decoded.as_ref()),
            cfg,
            zoom,
            pan_x,
            pan_y,
        );
        let lobby_rgba =
            compose_lobby_or_select_rgba(main_decoded.as_ref(), cfg, zoom, pan_x, pan_y, false);
        let select_rgba =
            compose_lobby_or_select_rgba(main_decoded.as_ref(), cfg, zoom, pan_x, pan_y, true);

        VguiPortraitSlotRgbaSet {
            panel_rgba,
            incap_rgba,
            lobby_rgba,
            select_rgba,
        }
    }

    /// Composes and encodes all 4 L4D2 VGUI VTF files plus `addonimage.jpg` (256x256).
    pub fn compose_and_encode_all(
        main_source_bytes: Option<&[u8]>,
        incap_source_bytes: Option<&[u8]>,
        settings: Option<&VguiPortraitSettings>,
    ) -> VguiPortraitEncodedSet {
        Self::compose_and_encode_all_with_overrides(
            main_source_bytes,
            None,
            incap_source_bytes,
            settings,
        )
    }

    /// Composes and encodes all 4 L4D2 VGUI VTF files plus `addonimage.jpg` (256x256), supporting
    /// optional independent HUD panel and incap image overrides.
    pub fn compose_and_encode_all_with_overrides(
        main_source_bytes: Option<&[u8]>,
        panel_source_bytes: Option<&[u8]>,
        incap_source_bytes: Option<&[u8]>,
        settings: Option<&VguiPortraitSettings>,
    ) -> VguiPortraitEncodedSet {
        let slots = Self::compose_all_four_slots_with_overrides(
            main_source_bytes,
            panel_source_bytes,
            incap_source_bytes,
            settings,
        );

        let panel_vtf = encode_vgui_bgra_vtf(&slots.panel_rgba, Self::PANEL_SIZE, Self::PANEL_SIZE);
        let incap_vtf =
            encode_vgui_bgra_vtf(&slots.incap_rgba, Self::INCAP_WIDTH, Self::INCAP_HEIGHT);
        let lobby_vtf = encode_vgui_bgra_vtf(&slots.lobby_rgba, Self::LOBBY_SIZE, Self::LOBBY_SIZE);
        let select_vtf =
            encode_vgui_bgra_vtf(&slots.select_rgba, Self::SELECT_SIZE, Self::SELECT_SIZE);
        let addon_image_jpg =
            encode_rgba_to_addon_jpg(&slots.lobby_rgba, Self::LOBBY_SIZE, Self::LOBBY_SIZE, 90);

        VguiPortraitEncodedSet {
            panel_vtf,
            incap_vtf,
            lobby_vtf,
            select_vtf,
            addon_image_jpg,
        }
    }

    /// Renders a studio background plate of the requested size and preset into a fresh RGBA8888 buffer.
    pub fn render_background_layer(
        width: usize,
        height: usize,
        preset: PortraitBackgroundPreset,
        custom_hex: Option<&str>,
        corner_radius: f32,
        draw_border: bool,
    ) -> Vec<u8> {
        let mut canvas = vec![0u8; width * height * 4];
        if preset == PortraitBackgroundPreset::Transparent || width == 0 || height == 0 {
            return canvas;
        }

        let pal = get_preset_palette(preset, custom_hex);
        let x1 = (width - 1) as i32;
        let y1 = (height - 1) as i32;
        let span_y = (y1 as f32).max(1.0);
        let glow_cx = width as f32 * 0.50;
        let glow_cy = height as f32 * 0.42;
        let glow_rad = width.max(height) as f32 * 0.62;

        for y in 0..height {
            let ty = (y as f32 / span_y).clamp(0.0, 1.0);
            let base_r = pal.top.0 as f32 + (pal.bot.0 as f32 - pal.top.0 as f32) * ty;
            let base_g = pal.top.1 as f32 + (pal.bot.1 as f32 - pal.top.1 as f32) * ty;
            let base_b = pal.top.2 as f32 + (pal.bot.2 as f32 - pal.top.2 as f32) * ty;

            for x in 0..width {
                let outer_cov =
                    compute_rounded_rect_coverage(x as i32, y as i32, 0, 0, x1, y1, corner_radius);
                if outer_cov <= 0.001 {
                    continue;
                }

                let mut r = base_r;
                let mut g = base_g;
                let mut b = base_b;

                if pal.glow_strength > 0.001 {
                    let dx = (x as f32 - glow_cx) / glow_rad;
                    let dy = (y as f32 - glow_cy) / glow_rad;
                    let d2 = dx * dx + dy * dy;
                    if d2 < 1.0 {
                        let falloff = (1.0 - d2) * (1.0 - d2) * pal.glow_strength;
                        r += (pal.glow.0 as f32 - r) * falloff;
                        g += (pal.glow.1 as f32 - g) * falloff;
                        b += (pal.glow.2 as f32 - b) * falloff;
                    }
                }

                let border_mix = if draw_border {
                    let inner_cov = compute_rounded_rect_coverage(
                        x as i32,
                        y as i32,
                        1,
                        1,
                        x1 - 1,
                        y1 - 1,
                        (corner_radius - 1.0).max(0.0),
                    );
                    (outer_cov - inner_cov).clamp(0.0, 1.0)
                } else {
                    0.0
                };

                let o = (y * width + x) * 4;
                canvas[o] = clamp_u8_round(r * (1.0 - border_mix) + pal.border.0 as f32 * border_mix);
                canvas[o + 1] =
                    clamp_u8_round(g * (1.0 - border_mix) + pal.border.1 as f32 * border_mix);
                canvas[o + 2] =
                    clamp_u8_round(b * (1.0 - border_mix) + pal.border.2 as f32 * border_mix);
                canvas[o + 3] = clamp_u8_round(255.0 * outer_cov);
            }
        }

        canvas
    }

    /// Samples a decoded RGBA source image into a square target buffer with alpha-weighted
    /// bilinear filtering, cover-aspect framing (top-anchored for tall images), zoom (`0.5..=3.0`),
    /// and normalized pan (`-1.0..=1.0`). Out-of-bounds pixels remain transparent `(0,0,0,0)`.
    pub fn sample_transformed_square_rgba(
        src: &DecodedRgbaImage,
        target_size: usize,
        zoom: f32,
        pan_x: f32,
        pan_y: f32,
    ) -> Vec<u8> {
        let zoom = zoom.clamp(0.5, 3.0);
        let pan_x = pan_x.clamp(-1.0, 1.0);
        let pan_y = pan_y.clamp(-1.0, 1.0);

        let sw = src.width;
        let sh = src.height;
        let mut dst = vec![0u8; target_size * target_size * 4];
        if sw == 0 || sh == 0 || target_size == 0 || src.rgba_bytes.len() < sw * sh * 4 {
            return dst;
        }

        let base_crop = sw.min(sh) as f32;
        let base_origin_x = (sw as f32 - base_crop) * 0.5;
        let base_origin_y = if sh > sw {
            ((sh as f32 - base_crop) * 0.15).min(sh as f32 - base_crop)
        } else {
            0.0
        };

        let crop_span = base_crop / zoom;
        let center_x = base_origin_x + base_crop * 0.5 - pan_x * (base_crop * 0.45);
        let center_y = base_origin_y + base_crop * 0.5 - pan_y * (base_crop * 0.45);
        let start_x = center_x - crop_span * 0.5;
        let start_y = center_y - crop_span * 0.5;

        let step = crop_span / target_size as f32;
        let s_bytes = &src.rgba_bytes;
        let sw_f = sw as f32;
        let sh_f = sh as f32;

        for y in 0..target_size {
            let sy = start_y + (y as f32 + 0.5) * step - 0.5;
            if sy < -0.5 || sy > sh_f - 0.5 {
                continue;
            }

            let y0 = (sy.floor() as i32).clamp(0, sh as i32 - 1) as usize;
            let y1 = (y0 + 1).min(sh - 1);
            let fy = (sy - y0 as f32).clamp(0.0, 1.0);
            let iy = 1.0 - fy;

            for x in 0..target_size {
                let sx = start_x + (x as f32 + 0.5) * step - 0.5;
                if sx < -0.5 || sx > sw_f - 0.5 {
                    continue;
                }

                let x0 = (sx.floor() as i32).clamp(0, sw as i32 - 1) as usize;
                let x1 = (x0 + 1).min(sw - 1);
                let fx = (sx - x0 as f32).clamp(0.0, 1.0);
                let ix = 1.0 - fx;

                let o00 = (y0 * sw + x0) * 4;
                let o10 = (y0 * sw + x1) * 4;
                let o01 = (y1 * sw + x0) * 4;
                let o11 = (y1 * sw + x1) * 4;

                let w00 = ix * iy;
                let w10 = fx * iy;
                let w01 = ix * fy;
                let w11 = fx * fy;

                let a00 = s_bytes[o00 + 3] as f32 / 255.0;
                let a10 = s_bytes[o10 + 3] as f32 / 255.0;
                let a01 = s_bytes[o01 + 3] as f32 / 255.0;
                let a11 = s_bytes[o11 + 3] as f32 / 255.0;

                let out_a = a00 * w00 + a10 * w10 + a01 * w01 + a11 * w11;
                if out_a <= 1e-4 {
                    continue;
                }

                let aw00 = a00 * w00;
                let aw10 = a10 * w10;
                let aw01 = a01 * w01;
                let aw11 = a11 * w11;

                let r = (s_bytes[o00] as f32 * aw00
                    + s_bytes[o10] as f32 * aw10
                    + s_bytes[o01] as f32 * aw01
                    + s_bytes[o11] as f32 * aw11)
                    / out_a;
                let g = (s_bytes[o00 + 1] as f32 * aw00
                    + s_bytes[o10 + 1] as f32 * aw10
                    + s_bytes[o01 + 1] as f32 * aw01
                    + s_bytes[o11 + 1] as f32 * aw11)
                    / out_a;
                let b = (s_bytes[o00 + 2] as f32 * aw00
                    + s_bytes[o10 + 2] as f32 * aw10
                    + s_bytes[o01 + 2] as f32 * aw01
                    + s_bytes[o11 + 2] as f32 * aw11)
                    / out_a;

                let doff = (y * target_size + x) * 4;
                dst[doff] = clamp_u8_round(r);
                dst[doff + 1] = clamp_u8_round(g);
                dst[doff + 2] = clamp_u8_round(b);
                dst[doff + 3] = clamp_u8_round(out_a * 255.0);
            }
        }

        dst
    }
}

struct PresetPalette {
    top: (u8, u8, u8),
    bot: (u8, u8, u8),
    glow: (u8, u8, u8),
    glow_strength: f32,
    border: (u8, u8, u8),
}

fn get_preset_palette(preset: PortraitBackgroundPreset, custom_hex: Option<&str>) -> PresetPalette {
    match preset {
        PortraitBackgroundPreset::WarmAmberBacklight => PresetPalette {
            top: (48, 30, 20),
            bot: (20, 14, 12),
            glow: (245, 158, 11),
            glow_strength: 0.42,
            border: (146, 92, 46),
        },
        PortraitBackgroundPreset::DeepTealNightFog => PresetPalette {
            top: (16, 46, 54),
            bot: (9, 21, 27),
            glow: (45, 212, 191),
            glow_strength: 0.30,
            border: (44, 114, 118),
        },
        PortraitBackgroundPreset::CrimsonAlert => PresetPalette {
            top: (64, 18, 24),
            bot: (24, 8, 11),
            glow: (225, 29, 72),
            glow_strength: 0.34,
            border: (136, 40, 50),
        },
        PortraitBackgroundPreset::SolidColor => {
            let (sr, sg, sb) = VguiPortraitSettings::try_parse_hex_rgb(custom_hex)
                .unwrap_or((30, 41, 59));
            PresetPalette {
                top: (sr, sg, sb),
                bot: (sr, sg, sb),
                glow: (sr, sg, sb),
                glow_strength: 0.0,
                border: (
                    sr.saturating_add(24),
                    sg.saturating_add(24),
                    sb.saturating_add(24),
                ),
            }
        }
        PortraitBackgroundPreset::SurvivalColdSteel | PortraitBackgroundPreset::Transparent => {
            PresetPalette {
                top: (28, 37, 50),
                bot: (20, 27, 37),
                glow: (56, 78, 108),
                glow_strength: 0.22,
                border: (56, 70, 88),
            }
        }
    }
}

fn compose_panel_rgba(
    src: Option<&DecodedRgbaImage>,
    cfg: &VguiPortraitSettings,
    zoom: f32,
    pan_x: f32,
    pan_y: f32,
) -> Vec<u8> {
    const SIZE: usize = VguiPortraitComposer::PANEL_SIZE;
    let mut canvas = VguiPortraitComposer::render_background_layer(
        SIZE,
        SIZE,
        cfg.background_preset,
        Some(cfg.custom_background_hex.as_str()),
        6.0,
        true,
    );

    let fg = prepare_foreground_square(
        src,
        SIZE,
        zoom,
        pan_x,
        pan_y,
        cfg.background_preset != PortraitBackgroundPreset::Transparent,
        6.0,
    );
    composite_layer_over(&mut canvas, SIZE, SIZE, &fg, SIZE, SIZE, 0, 0, false);
    canvas
}

fn compose_incap_rgba(
    src: Option<&DecodedRgbaImage>,
    cfg: &VguiPortraitSettings,
    zoom: f32,
    pan_x: f32,
    pan_y: f32,
) -> Vec<u8> {
    const W: usize = VguiPortraitComposer::INCAP_WIDTH;
    const H: usize = VguiPortraitComposer::INCAP_HEIGHT;
    let mut canvas = vec![0u8; W * H * 4];

    // 1. Main critical crimson card body (x=14..228, y=18..116, 4px rounded corners)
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

    // 2. Tactical diagonal stripe + ECG pulse accent (x=92..220, y=22..58)
    draw_incap_right_accent(&mut canvas, W, H, 92, 22, 220, 58);

    // 3. Lower dark HUD status slot (x=18..224, y=62..114)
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

    // 4. Strictly 1:1 square character bust (62x62 at x=20..82, y=0..62)
    const BUST_SIZE: usize = 62;
    let bust = prepare_foreground_square(src, BUST_SIZE, zoom, pan_x, pan_y, true, 5.0);
    composite_layer_over(
        &mut canvas,
        W,
        H,
        &bust,
        BUST_SIZE,
        BUST_SIZE,
        20,
        0,
        cfg.apply_incap_injured_tint,
    );

    canvas
}

fn compose_lobby_or_select_rgba(
    src: Option<&DecodedRgbaImage>,
    cfg: &VguiPortraitSettings,
    zoom: f32,
    pan_x: f32,
    pan_y: f32,
    is_select_card: bool,
) -> Vec<u8> {
    const SIZE: usize = VguiPortraitComposer::LOBBY_SIZE;
    if cfg.background_preset == PortraitBackgroundPreset::Transparent {
        let mut transparent_canvas = vec![0u8; SIZE * SIZE * 4];
        let fg_only = prepare_foreground_square(src, SIZE, zoom, pan_x, pan_y, false, 0.0);
        composite_layer_over(
            &mut transparent_canvas,
            SIZE,
            SIZE,
            &fg_only,
            SIZE,
            SIZE,
            0,
            0,
            false,
        );
        return transparent_canvas;
    }

    let mut canvas = VguiPortraitComposer::render_background_layer(
        SIZE,
        SIZE,
        cfg.background_preset,
        Some(cfg.custom_background_hex.as_str()),
        8.0,
        true,
    );

    const INSET: usize = 8;
    let portrait_size = SIZE - INSET * 2;
    let pal = get_preset_palette(
        cfg.background_preset,
        Some(cfg.custom_background_hex.as_str()),
    );

    let fg = prepare_foreground_square(src, portrait_size, zoom, pan_x, pan_y, true, 4.0);
    composite_layer_over(
        &mut canvas,
        SIZE,
        SIZE,
        &fg,
        portrait_size,
        portrait_size,
        INSET as i32,
        INSET as i32,
        false,
    );

    if is_select_card {
        // Gentle bottom studio vignette so L4D2 character-select overlay text remains crisp
        let vig_start = (SIZE as f32 * 0.72) as usize;
        let denom = (SIZE - 5 - vig_start).max(1) as f32;
        for y in vig_start..(SIZE - 5) {
            let t = (y - vig_start) as f32 / denom;
            let a = (t * t * 92.0).round().clamp(0.0, 92.0) as u8;
            if a == 0 {
                continue;
            }
            for x in 6..(SIZE - 6) {
                blend_pixel(&mut canvas, SIZE, SIZE, x as i32, y as i32, 8, 12, 18, a);
            }
        }
    }

    draw_rounded_rect_outline(
        &mut canvas,
        SIZE,
        SIZE,
        5,
        5,
        (SIZE - 6) as i32,
        (SIZE - 6) as i32,
        5.0,
        (
            pal.border.0.saturating_add(18),
            pal.border.1.saturating_add(18),
            pal.border.2.saturating_add(18),
            175,
        ),
    );

    canvas
}

fn prepare_foreground_square(
    src: Option<&DecodedRgbaImage>,
    size: usize,
    zoom: f32,
    pan_x: f32,
    pan_y: f32,
    apply_rounded_mask_if_opaque: bool,
    corner_radius: f32,
) -> Vec<u8> {
    let Some(src) = src else {
        return create_default_placeholder_portrait_rgba(size, size);
    };

    let mut square =
        VguiPortraitComposer::sample_transformed_square_rgba(src, size, zoom, pan_x, pan_y);
    if apply_rounded_mask_if_opaque && !has_transparent_cutout_corners(&square, size, size) {
        apply_rounded_alpha_mask(&mut square, size, size, corner_radius);
    }
    square
}

fn try_decode(bytes: Option<&[u8]>) -> Option<DecodedRgbaImage> {
    let bytes = bytes.filter(|b| !b.is_empty())?;
    VtfWriter::decode_to_rgba(bytes).ok()
}

fn encode_vgui_bgra_vtf(rgba: &[u8], width: usize, height: usize) -> Vec<u8> {
    let count = width * height;
    let mut sum_r = 0u64;
    let mut sum_g = 0u64;
    let mut sum_b = 0u64;
    for px in rgba.chunks_exact(4).take(count) {
        sum_r += px[0] as u64;
        sum_g += px[1] as u64;
        sum_b += px[2] as u64;
    }
    let inv = if count > 0 {
        1.0 / (count as f64 * 255.0)
    } else {
        0.0
    };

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
        (sum_r as f64 * inv) as f32,
        (sum_g as f64 * inv) as f32,
        (sum_b as f64 * inv) as f32,
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_solid_tga(r: u8, g: u8, b: u8, a: u8, w: usize, h: usize) -> Vec<u8> {
        let mut rgba = vec![0u8; w * h * 4];
        for px in rgba.chunks_exact_mut(4) {
            px[0] = r;
            px[1] = g;
            px[2] = b;
            px[3] = a;
        }
        VtfWriter::encode_rgba_to_tga(&rgba, w, h)
    }

    fn read_u16_le(buf: &[u8], off: usize) -> u16 {
        u16::from_le_bytes([buf[off], buf[off + 1]])
    }

    #[test]
    fn compose_and_encode_all_produces_four_vtfs_and_addon_jpg() {
        let main_tga = make_solid_tga(180, 200, 220, 255, 64, 64);
        let cfg = VguiPortraitSettings::default();
        let encoded = VguiPortraitComposer::compose_and_encode_all(Some(&main_tga), None, Some(&cfg));

        // Verify VTF signatures and exact Valve L4D2 resolutions
        assert_eq!(&encoded.panel_vtf[0..4], b"VTF\0");
        assert_eq!(read_u16_le(&encoded.panel_vtf, 16), 128);
        assert_eq!(read_u16_le(&encoded.panel_vtf, 18), 128);
        assert_eq!(encoded.panel_vtf.len(), 80 + 128 * 128 * 4);

        assert_eq!(&encoded.incap_vtf[0..4], b"VTF\0");
        assert_eq!(read_u16_le(&encoded.incap_vtf, 16), 256);
        assert_eq!(read_u16_le(&encoded.incap_vtf, 18), 128);
        assert_eq!(encoded.incap_vtf.len(), 80 + 256 * 128 * 4);

        assert_eq!(&encoded.lobby_vtf[0..4], b"VTF\0");
        assert_eq!(read_u16_le(&encoded.lobby_vtf, 16), 256);
        assert_eq!(read_u16_le(&encoded.lobby_vtf, 18), 256);
        assert_eq!(encoded.lobby_vtf.len(), 80 + 256 * 256 * 4);

        assert_eq!(&encoded.select_vtf[0..4], b"VTF\0");
        assert_eq!(read_u16_le(&encoded.select_vtf, 16), 256);
        assert_eq!(read_u16_le(&encoded.select_vtf, 18), 256);
        assert_eq!(encoded.select_vtf.len(), 80 + 256 * 256 * 4);

        // Addon JPEG magic bytes
        assert!(encoded.addon_image_jpg.len() > 200);
        assert_eq!(&encoded.addon_image_jpg[0..2], &[0xFF, 0xD8]);
    }

    #[test]
    fn incap_card_has_transparent_margin_and_natural_desaturation() {
        let main_tga = make_solid_tga(80, 200, 140, 255, 64, 64);

        let mut cfg_desat = VguiPortraitSettings::default();
        cfg_desat.apply_incap_injured_tint = true;
        let desat =
            VguiPortraitComposer::compose_all_four_slots(Some(&main_tga), None, Some(&cfg_desat));

        let mut cfg_color = VguiPortraitSettings::default();
        cfg_color.apply_incap_injured_tint = false;
        let color =
            VguiPortraitComposer::compose_all_four_slots(Some(&main_tga), None, Some(&cfg_color));

        // Top-left margin (0, 0) must stay fully transparent (A == 0)
        assert_eq!(desat.incap_rgba[3], 0);
        // Center of bust at (50, 30) must be neutral grayscale when desaturated, vs colored when disabled
        let off = (30 * 256 + 50) * 4;
        assert_eq!(desat.incap_rgba[off], desat.incap_rgba[off + 1]);
        assert_eq!(desat.incap_rgba[off + 1], desat.incap_rgba[off + 2]);
        assert!(color.incap_rgba[off + 1] > color.incap_rgba[off] + 60);
    }

    #[test]
    fn independent_panel_and_incap_overrides_compose_distinct_slots() {
        let main_tga = make_solid_tga(220, 40, 40, 255, 64, 64);
        let panel_tga = make_solid_tga(40, 220, 40, 255, 64, 64);
        let incap_tga = make_solid_tga(40, 80, 220, 255, 64, 64);

        let mut cfg = VguiPortraitSettings::default();
        cfg.use_custom_panel_image = true;
        cfg.use_custom_incap_image = true;
        cfg.apply_incap_injured_tint = false;

        let slots = VguiPortraitComposer::compose_all_four_slots_with_overrides(
            Some(&main_tga),
            Some(&panel_tga),
            Some(&incap_tga),
            Some(&cfg),
        );

        let panel_px = (64 * 128 + 64) * 4;
        let lobby_px = (128 * 256 + 128) * 4;
        let incap_px = (30 * 256 + 50) * 4;
        // Panel is green, lobby is red, incap bust is blue
        assert!(slots.panel_rgba[panel_px + 1] > slots.panel_rgba[panel_px] + 100);
        assert!(slots.lobby_rgba[lobby_px] > slots.lobby_rgba[lobby_px + 1] + 100);
        assert!(slots.incap_rgba[incap_px + 2] > slots.incap_rgba[incap_px] + 100);
    }

    #[test]
    fn background_presets_and_zoom_pan_work() {
        let presets = [
            PortraitBackgroundPreset::SurvivalColdSteel,
            PortraitBackgroundPreset::WarmAmberBacklight,
            PortraitBackgroundPreset::DeepTealNightFog,
            PortraitBackgroundPreset::CrimsonAlert,
            PortraitBackgroundPreset::SolidColor,
            PortraitBackgroundPreset::Transparent,
        ];
        for preset in presets {
            let bg = VguiPortraitComposer::render_background_layer(
                32,
                32,
                preset,
                Some("#336699"),
                4.0,
                true,
            );
            assert_eq!(bg.len(), 32 * 32 * 4);
            let center = (16 * 32 + 16) * 4;
            if preset == PortraitBackgroundPreset::Transparent {
                assert_eq!(bg[center + 3], 0);
            } else {
                assert_eq!(bg[center + 3], 255);
            }
            if preset == PortraitBackgroundPreset::SolidColor {
                assert_eq!(&bg[center..center + 3], &[0x33, 0x66, 0x99]);
            }
        }

        // Zoom out + pan leaves out-of-bounds pixels transparent
        let src = DecodedRgbaImage {
            rgba_bytes: vec![255u8; 32 * 32 * 4],
            width: 32,
            height: 32,
        };
        let sampled = VguiPortraitComposer::sample_transformed_square_rgba(&src, 32, 0.5, 0.8, 0.8);
        assert_eq!(sampled[3], 0); // corner is outside zoomed-out shifted square
    }
}
