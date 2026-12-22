//! Pure Rust BC1 (DXT1) and BC3 (DXT5) 4x4 block texture compressor for Source VTF encoding.
//!
//! Uses covariance-matrix power iteration (6 iterations) to fit the dominant color principal axis
//! per 4x4 block rather than fixed AABB insets, and 8-level interpolated alpha blocks for BC3/DXT5.

pub struct DxtEncoder;

impl DxtEncoder {
    /// Encodes an RGBA8888 pixel buffer into BC1 (DXT1) 4x4 blocks (8 bytes per block).
    pub fn encode_dxt1(rgba: &[u8], width: usize, height: usize) -> Vec<u8> {
        let bw = width.div_ceil(4).max(1);
        let bh = height.div_ceil(4).max(1);
        let mut output = vec![0u8; bw * bh * 8];
        if width == 0 || height == 0 || rgba.len() < width * height * 4 {
            return output;
        }

        let mut block = [0u8; 64];
        let mut dst = 0usize;

        for by in 0..bh {
            for bx in 0..bw {
                extract_block(rgba, width, height, bx * 4, by * 4, &mut block);
                compress_color_block(&block, &mut output[dst..dst + 8]);
                dst += 8;
            }
        }
        output
    }

    /// Encodes an RGBA8888 pixel buffer into BC3 (DXT5) 4x4 blocks (16 bytes per block).
    pub fn encode_dxt5(rgba: &[u8], width: usize, height: usize) -> Vec<u8> {
        let bw = width.div_ceil(4).max(1);
        let bh = height.div_ceil(4).max(1);
        let mut output = vec![0u8; bw * bh * 16];
        if width == 0 || height == 0 || rgba.len() < width * height * 4 {
            return output;
        }

        let mut block = [0u8; 64];
        let mut dst = 0usize;

        for by in 0..bh {
            for bx in 0..bw {
                extract_block(rgba, width, height, bx * 4, by * 4, &mut block);
                compress_alpha_block(&block, &mut output[dst..dst + 8]);
                compress_color_block(&block, &mut output[dst + 8..dst + 16]);
                dst += 16;
            }
        }
        output
    }
}

fn extract_block(
    rgba: &[u8],
    width: usize,
    height: usize,
    x0: usize,
    y0: usize,
    block: &mut [u8; 64],
) {
    let mut p = 0usize;
    for dy in 0..4 {
        let sy = (y0 + dy).min(height - 1);
        let row = sy * width;
        for dx in 0..4 {
            let sx = (x0 + dx).min(width - 1);
            let src = (row + sx) * 4;
            block[p] = rgba[src];
            block[p + 1] = rgba[src + 1];
            block[p + 2] = rgba[src + 2];
            block[p + 3] = rgba[src + 3];
            p += 4;
        }
    }
}

fn compress_alpha_block(block: &[u8; 64], dst: &mut [u8]) {
    let mut min_a = 255u8;
    let mut max_a = 0u8;
    for i in 0..16 {
        let a = block[i * 4 + 3];
        if a < min_a {
            min_a = a;
        }
        if a > max_a {
            max_a = a;
        }
    }

    dst[0] = max_a;
    dst[1] = min_a;

    if max_a == min_a {
        dst[2..8].fill(0);
        return;
    }

    let mut palette = [0i32; 8];
    palette[0] = max_a as i32;
    palette[1] = min_a as i32;
    for k in 1..=6 {
        palette[k + 1] = ((7 - k as i32) * (max_a as i32) + (k as i32) * (min_a as i32) + 3) / 7;
    }

    let mut bits = 0u64;
    for i in 0..16 {
        let a = block[i * 4 + 3] as i32;
        let mut best_idx = 0usize;
        let mut best_err = i32::MAX;
        for (k, &pal) in palette.iter().enumerate() {
            let err = (a - pal).abs();
            if err < best_err {
                best_err = err;
                best_idx = k;
            }
        }
        bits |= (best_idx as u64) << (3 * i);
    }

    for i in 0..6 {
        dst[2 + i] = ((bits >> (8 * i)) & 0xFF) as u8;
    }
}

fn compress_color_block(block: &[u8; 64], dst: &mut [u8]) {
    let mut min_r = 255i32;
    let mut min_g = 255i32;
    let mut min_b = 255i32;
    let mut max_r = 0i32;
    let mut max_g = 0i32;
    let mut max_b = 0i32;
    let mut mean_r = 0.0f32;
    let mut mean_g = 0.0f32;
    let mut mean_b = 0.0f32;

    for i in 0..16 {
        let r = block[i * 4] as i32;
        let g = block[i * 4 + 1] as i32;
        let b = block[i * 4 + 2] as i32;
        if r < min_r {
            min_r = r;
        }
        if g < min_g {
            min_g = g;
        }
        if b < min_b {
            min_b = b;
        }
        if r > max_r {
            max_r = r;
        }
        if g > max_g {
            max_g = g;
        }
        if b > max_b {
            max_b = b;
        }
        mean_r += r as f32;
        mean_g += g as f32;
        mean_b += b as f32;
    }

    mean_r *= 1.0 / 16.0;
    mean_g *= 1.0 / 16.0;
    mean_b *= 1.0 / 16.0;

    let mut end0_r = max_r;
    let mut end0_g = max_g;
    let mut end0_b = max_b;
    let mut end1_r = min_r;
    let mut end1_g = min_g;
    let mut end1_b = min_b;

    // Estimate the dominant color axis via covariance matrix power iteration
    let mut vx = (max_r - min_r) as f32;
    let mut vy = (max_g - min_g) as f32;
    let mut vz = (max_b - min_b) as f32;
    let v_len = (vx * vx + vy * vy + vz * vz).sqrt();
    if v_len > 1e-4 {
        let mut cov_rr = 0.0f32;
        let mut cov_rg = 0.0f32;
        let mut cov_rb = 0.0f32;
        let mut cov_gg = 0.0f32;
        let mut cov_gb = 0.0f32;
        let mut cov_bb = 0.0f32;
        for i in 0..16 {
            let dr = block[i * 4] as f32 - mean_r;
            let dg = block[i * 4 + 1] as f32 - mean_g;
            let db = block[i * 4 + 2] as f32 - mean_b;
            cov_rr += dr * dr;
            cov_rg += dr * dg;
            cov_rb += dr * db;
            cov_gg += dg * dg;
            cov_gb += dg * db;
            cov_bb += db * db;
        }

        vx /= v_len;
        vy /= v_len;
        vz /= v_len;
        for _ in 0..6 {
            let nx = cov_rr * vx + cov_rg * vy + cov_rb * vz;
            let ny = cov_rg * vx + cov_gg * vy + cov_gb * vz;
            let nz = cov_rb * vx + cov_gb * vy + cov_bb * vz;
            let n_len = (nx * nx + ny * ny + nz * nz).sqrt();
            if n_len <= 1e-6 {
                break;
            }
            vx = nx / n_len;
            vy = ny / n_len;
            vz = nz / n_len;
        }

        let mut min_proj = f32::INFINITY;
        let mut max_proj = f32::NEG_INFINITY;
        let mut min_idx = 0usize;
        let mut max_idx = 0usize;
        for i in 0..16 {
            let proj = (block[i * 4] as f32 - mean_r) * vx
                + (block[i * 4 + 1] as f32 - mean_g) * vy
                + (block[i * 4 + 2] as f32 - mean_b) * vz;
            if proj < min_proj {
                min_proj = proj;
                min_idx = i;
            }
            if proj > max_proj {
                max_proj = proj;
                max_idx = i;
            }
        }

        end0_r = block[max_idx * 4] as i32;
        end0_g = block[max_idx * 4 + 1] as i32;
        end0_b = block[max_idx * 4 + 2] as i32;
        end1_r = block[min_idx * 4] as i32;
        end1_g = block[min_idx * 4 + 1] as i32;
        end1_b = block[min_idx * 4 + 2] as i32;
    }

    let mut c0 = to_rgb565(end0_r, end0_g, end0_b);
    let mut c1 = to_rgb565(end1_r, end1_g, end1_b);

    // Enforce 4-color opaque mode (c0 > c1)
    if c0 < c1 {
        std::mem::swap(&mut c0, &mut c1);
    }

    dst[0] = (c0 & 0xFF) as u8;
    dst[1] = (c0 >> 8) as u8;
    dst[2] = (c1 & 0xFF) as u8;
    dst[3] = (c1 >> 8) as u8;

    if c0 == c1 {
        dst[4..8].fill(0);
        return;
    }

    let (r0, g0, b0) = from_rgb565(c0);
    let (r1, g1, b1) = from_rgb565(c1);
    let pr = [r0, r1, (2 * r0 + r1 + 1) / 3, (r0 + 2 * r1 + 1) / 3];
    let pg = [g0, g1, (2 * g0 + g1 + 1) / 3, (g0 + 2 * g1 + 1) / 3];
    let pb = [b0, b1, (2 * b0 + b1 + 1) / 3, (b0 + 2 * b1 + 1) / 3];

    let mut indices = 0u32;
    for i in 0..16 {
        let r = block[i * 4] as i32;
        let g = block[i * 4 + 1] as i32;
        let b = block[i * 4 + 2] as i32;

        let mut best_idx = 0u32;
        let mut best_dist = i32::MAX;
        for k in 0..4 {
            let dr = r - pr[k];
            let dg = g - pg[k];
            let db = b - pb[k];
            let dist = dr * dr + dg * dg + db * db;
            if dist < best_dist {
                best_dist = dist;
                best_idx = k as u32;
            }
        }
        indices |= best_idx << (2 * i);
    }

    dst[4] = (indices & 0xFF) as u8;
    dst[5] = ((indices >> 8) & 0xFF) as u8;
    dst[6] = ((indices >> 16) & 0xFF) as u8;
    dst[7] = ((indices >> 24) & 0xFF) as u8;
}

#[inline]
fn to_rgb565(r: i32, g: i32, b: i32) -> u16 {
    let r5 = (r.clamp(0, 255) * 31 + 127) / 255;
    let g6 = (g.clamp(0, 255) * 63 + 127) / 255;
    let b5 = (b.clamp(0, 255) * 31 + 127) / 255;
    ((r5 << 11) | (g6 << 5) | b5) as u16
}

#[inline]
fn from_rgb565(c: u16) -> (i32, i32, i32) {
    let r5 = ((c >> 11) & 31) as i32;
    let g6 = ((c >> 5) & 63) as i32;
    let b5 = (c & 31) as i32;
    (
        (r5 << 3) | (r5 >> 2),
        (g6 << 2) | (g6 >> 4),
        (b5 << 3) | (b5 >> 2),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn decode_dxt1_block(block: &[u8]) -> [[u8; 4]; 16] {
        let c0 = u16::from_le_bytes([block[0], block[1]]);
        let c1 = u16::from_le_bytes([block[2], block[3]]);
        let idx = u32::from_le_bytes([block[4], block[5], block[6], block[7]]);
        let (r0, g0, b0) = from_rgb565(c0);
        let (r1, g1, b1) = from_rgb565(c1);
        let pal = [
            [r0 as u8, g0 as u8, b0 as u8, 255],
            [r1 as u8, g1 as u8, b1 as u8, 255],
            [
                ((2 * r0 + r1 + 1) / 3) as u8,
                ((2 * g0 + g1 + 1) / 3) as u8,
                ((2 * b0 + b1 + 1) / 3) as u8,
                255,
            ],
            [
                ((r0 + 2 * r1 + 1) / 3) as u8,
                ((g0 + 2 * g1 + 1) / 3) as u8,
                ((b0 + 2 * b1 + 1) / 3) as u8,
                255,
            ],
        ];
        let mut out = [[0u8; 4]; 16];
        for i in 0..16 {
            out[i] = pal[((idx >> (2 * i)) & 3) as usize];
        }
        out
    }

    fn decode_dxt5_alpha_block(block: &[u8]) -> [u8; 16] {
        let a0 = block[0] as i32;
        let a1 = block[1] as i32;
        let mut pal = [0u8; 8];
        pal[0] = a0 as u8;
        pal[1] = a1 as u8;
        for k in 1..=6 {
            pal[k + 1] = (((7 - k as i32) * a0 + (k as i32) * a1 + 3) / 7) as u8;
        }
        let mut bits = 0u64;
        for i in 0..6 {
            bits |= (block[2 + i] as u64) << (8 * i);
        }
        let mut out = [0u8; 16];
        for i in 0..16 {
            out[i] = pal[((bits >> (3 * i)) & 7) as usize];
        }
        out
    }

    #[test]
    fn dxt1_solid_color_block_round_trips() {
        let mut rgba = Vec::with_capacity(4 * 4 * 4);
        for _ in 0..16 {
            rgba.extend_from_slice(&[200, 100, 50, 255]);
        }
        let encoded = DxtEncoder::encode_dxt1(&rgba, 4, 4);
        assert_eq!(encoded.len(), 8);
        let decoded = decode_dxt1_block(&encoded);
        for px in decoded {
            assert!((px[0] as i32 - 200).abs() <= 8);
            assert!((px[1] as i32 - 100).abs() <= 4);
            assert!((px[2] as i32 - 50).abs() <= 8);
        }
    }

    #[test]
    fn dxt1_gradient_enforces_4_color_mode_and_fits_principal_axis() {
        let mut rgba = Vec::with_capacity(4 * 4 * 4);
        for i in 0..16 {
            let t = i * 16;
            rgba.extend_from_slice(&[t as u8, (255 - t) as u8, (t / 2) as u8, 255]);
        }
        let encoded = DxtEncoder::encode_dxt1(&rgba, 4, 4);
        assert_eq!(encoded.len(), 8);
        let c0 = u16::from_le_bytes([encoded[0], encoded[1]]);
        let c1 = u16::from_le_bytes([encoded[2], encoded[3]]);
        assert!(c0 > c1, "must enforce 4-color opaque mode (c0 > c1)");

        let decoded = decode_dxt1_block(&encoded);
        let mut total_err = 0f64;
        for i in 0..16 {
            let dr = decoded[i][0] as f64 - rgba[i * 4] as f64;
            let dg = decoded[i][1] as f64 - rgba[i * 4 + 1] as f64;
            let db = decoded[i][2] as f64 - rgba[i * 4 + 2] as f64;
            total_err += (dr * dr + dg * dg + db * db).sqrt();
        }
        assert!(total_err / 16.0 < 28.0, "average RGB error too high: {}", total_err / 16.0);
    }

    #[test]
    fn dxt5_preserves_interpolated_alpha_ramp_and_handles_non_multiple_of_4() {
        let mut rgba = Vec::with_capacity(4 * 4 * 4);
        for i in 0..16 {
            let a = (i * 17) as u8;
            rgba.extend_from_slice(&[240, 180, 120, a]);
        }
        let encoded = DxtEncoder::encode_dxt5(&rgba, 4, 4);
        assert_eq!(encoded.len(), 16);
        let alphas = decode_dxt5_alpha_block(&encoded[0..8]);
        assert_eq!(alphas[0], 0);
        assert_eq!(alphas[15], 255);
        for i in 0..16 {
            let expected = (i * 17) as i32;
            assert!((alphas[i] as i32 - expected).abs() <= 20);
        }

        // Non-multiple-of-4 dimensions (e.g. 2x2 and 5x3) clamp cleanly without panicking
        let small = vec![128u8; 2 * 2 * 4];
        assert_eq!(DxtEncoder::encode_dxt1(&small, 2, 2).len(), 8);
        assert_eq!(DxtEncoder::encode_dxt5(&small, 2, 2).len(), 16);

        let odd = vec![200u8; 5 * 3 * 4];
        assert_eq!(DxtEncoder::encode_dxt1(&odd, 5, 3).len(), 2 * 8);
        assert_eq!(DxtEncoder::encode_dxt5(&odd, 5, 3).len(), 2 * 16);
    }
}
