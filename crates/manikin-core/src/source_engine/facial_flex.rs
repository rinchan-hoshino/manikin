//! Export-exact facial VTA & compiled MDL/VVD flex previewer.
//!
//! 1:1 port of C# `Manikin.Core.SourceEngine.FacialFlexPreviewer` with full 4-language
//! `manikin-i18n` localization (`En`, `ZhCn`, `ZhTw`, `Ja`) and compiled Source Engine
//! `mstudioflexrule_t` RPN opcode evaluation.

use std::collections::HashMap;

use glam::Vec3;
use manikin_i18n::{tr, ResolvedLanguage, TrKey};

use crate::exporters::{RetargetedMeshPart, VtaWriter};

use super::mdl_reader::SourceMdlArchive;

/// Built-in facial expression preview presets for the 3D viewport and Portrait Studio.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(u8)]
pub enum FacialExpressionPreset {
    #[default]
    None = 0,
    SpeakAa = 1,
    SpeakOh = 2,
    Smile = 3,
    Blink = 4,
    Pain = 5,
}

impl FacialExpressionPreset {
    pub const ALL: [FacialExpressionPreset; 6] = [
        Self::None,
        Self::SpeakAa,
        Self::SpeakOh,
        Self::Smile,
        Self::Blink,
        Self::Pain,
    ];

    /// Localization key for this facial expression preset.
    #[inline]
    pub const fn tr_key(self) -> TrKey {
        match self {
            Self::None => TrKey::FlexPresetNone,
            Self::SpeakAa => TrKey::FlexPresetSpeakAa,
            Self::SpeakOh => TrKey::FlexPresetSpeakOh,
            Self::Smile => TrKey::FlexPresetSmile,
            Self::Blink => TrKey::FlexPresetBlink,
            Self::Pain => TrKey::FlexPresetPain,
        }
    }

    /// Localized display label in `lang` (zero hardcoded UI strings).
    #[inline]
    pub const fn display_name(self, lang: ResolvedLanguage) -> &'static str {
        tr(lang, self.tr_key())
    }
}

/// Result of evaluating facial flex channels onto a head mesh part.
#[derive(Debug, Clone, Default)]
pub struct DeformedFacialMesh {
    pub positions: Vec<Vec3>,
    pub normals: Vec<Vec3>,
    pub active_channel_weights: HashMap<String, f32>,
}

/// Valve StudioMDL `mstudioflexop_t::op` bytecode constants (`public/studio.h`).
pub struct StudioFlexOp;

impl StudioFlexOp {
    pub const CONST: i32 = 1;
    pub const FETCH1: i32 = 2;
    pub const FETCH2: i32 = 3;
    pub const ADD: i32 = 4;
    pub const SUB: i32 = 5;
    pub const MUL: i32 = 6;
    pub const DIV: i32 = 7;
    pub const NEG: i32 = 8;
    pub const EXP: i32 = 9;
    pub const OPEN: i32 = 10;
    pub const CLOSE: i32 = 11;
    pub const COMMA: i32 = 12;
    pub const MAX: i32 = 13;
    pub const MIN: i32 = 14;
    pub const TWO_WAY_0: i32 = 15;
    pub const TWO_WAY_1: i32 = 16;
    pub const NWAY: i32 = 17;
    pub const COMBO: i32 = 18;
    pub const DOMINATE: i32 = 19;
    pub const DME_LOWER_EYELID: i32 = 20;
    pub const DME_UPPER_EYELID: i32 = 21;
}

/// Export-exact facial VTA & compiled MDL flex previewer that evaluates
/// `RetargetedMeshPart.flex_channels` using the exact `[min, max]` controller bounds emitted
/// by [`VtaWriter::resolve_controller_binding`], as well as compiled MDL `flex_rules`.
pub struct FacialFlexPreviewer;

impl FacialFlexPreviewer {
    /// Returns the localized display label for a facial expression preset.
    #[inline]
    pub const fn get_display_name(
        preset: FacialExpressionPreset,
        lang: ResolvedLanguage,
    ) -> &'static str {
        preset.display_name(lang)
    }

    /// Returns canonical flex channel weights for `preset` scaled by `weight` (`[0.0, 1.0]`).
    pub fn get_preset_channel_weights(
        preset: FacialExpressionPreset,
        weight: f32,
    ) -> HashMap<String, f32> {
        let w = if weight.is_finite() {
            weight.clamp(0.0, 1.0)
        } else {
            0.0
        };
        let mut map = HashMap::new();
        if preset == FacialExpressionPreset::None || w <= 1e-5 {
            return map;
        }

        match preset {
            FacialExpressionPreset::None => {}
            FacialExpressionPreset::SpeakAa => {
                // VRChat visemes (vrc.v_aa / vrc.v_e / vrc.v_oh / vrc.v_ou) are mutually exclusive;
                // never stack jaw_drop + lip_part above 1.0x or inner oral-cavity geometry pokes through lips.
                map.insert("jaw_drop".to_owned(), 0.85 * w);
            }
            FacialExpressionPreset::SpeakOh => {
                map.insert("lip_funnel".to_owned(), 0.85 * w);
            }
            FacialExpressionPreset::Smile => {
                map.insert("smile".to_owned(), 0.90 * w);
            }
            FacialExpressionPreset::Blink => {
                map.insert("blink".to_owned(), 1.00 * w);
                map.insert("left_lid_closer".to_owned(), 1.00 * w);
                map.insert("right_lid_closer".to_owned(), 1.00 * w);
            }
            FacialExpressionPreset::Pain => {
                map.insert("jaw_drop".to_owned(), 0.55 * w);
                map.insert("frown".to_owned(), 0.80 * w);
                map.insert("brow_lower".to_owned(), 0.85 * w);
                map.insert("blink".to_owned(), 0.50 * w);
            }
        }

        map
    }

    /// Evaluates a preset expression onto `head_part` at `weight` (`[0.0, 1.0]`).
    pub fn evaluate(
        head_part: &RetargetedMeshPart,
        preset: FacialExpressionPreset,
        weight: f32,
    ) -> DeformedFacialMesh {
        let mut weights = Self::get_preset_channel_weights(preset, weight);
        // Avoid double-driving blink + left/right_lid_closer when unified "blink" channel exists
        if preset == FacialExpressionPreset::Blink
            && head_part
                .flex_channels
                .iter()
                .any(|c| c.name.eq_ignore_ascii_case("blink"))
        {
            weights.remove("left_lid_closer");
            weights.remove("right_lid_closer");
        }

        Self::evaluate_custom(head_part, &weights)
    }

    /// Evaluates arbitrary per-channel flex weights onto `head_part`, clamping each channel to
    /// its exact [`VtaWriter::resolve_controller_binding`] bounds and normalizing mutually
    /// exclusive mouth visemes so their combined sum never exceeds `1.0`.
    pub fn evaluate_custom(
        head_part: &RetargetedMeshPart,
        channel_weights: &HashMap<String, f32>,
    ) -> DeformedFacialMesh {
        let vert_count = head_part.vertices.len();
        let mut positions = Vec::with_capacity(vert_count);
        let mut normals = Vec::with_capacity(vert_count);
        for v in &head_part.vertices {
            positions.push(v.position);
            normals.push(v.normal);
        }

        let mut active = HashMap::new();
        if head_part.flex_channels.is_empty() || channel_weights.is_empty() {
            return DeformedFacialMesh {
                positions,
                normals,
                active_channel_weights: active,
            };
        }

        let weights_ci: HashMap<String, f32> = channel_weights
            .iter()
            .map(|(k, &v)| (k.to_ascii_lowercase(), v))
            .collect();

        // Clamp per-channel weights to exact VtaWriter controller bounds and ensure mutually-exclusive
        // mouth-opening visemes never sum above 1.0x (preventing oral-cavity poke-through).
        let mut clamped_weights: HashMap<String, f32> = HashMap::new();
        let mut mouth_viseme_sum = 0.0_f32;
        for ch in &head_part.flex_channels {
            let lower = ch.name.to_ascii_lowercase();
            let Some(&raw_w) = weights_ci.get(&lower) else {
                continue;
            };

            let binding = VtaWriter::resolve_controller_binding(&ch.name);
            let (min_bound, max_bound) = binding
                .controllers
                .first()
                .map(|c| (c.range_min, c.range_max))
                .unwrap_or((0.0, 1.0));
            let w = if raw_w.is_finite() {
                raw_w.clamp(min_bound, max_bound)
            } else {
                0.0
            };
            if w.abs() <= 1e-5 {
                continue;
            }

            clamped_weights.insert(lower, w);
            if Self::is_mutually_exclusive_mouth_viseme(&ch.name) {
                mouth_viseme_sum += w.abs();
            }
        }

        let mouth_viseme_scale = if mouth_viseme_sum > 1.0 {
            1.0 / mouth_viseme_sum
        } else {
            1.0
        };

        let mut touched_normal = vec![false; vert_count];
        for ch in &head_part.flex_channels {
            let lower = ch.name.to_ascii_lowercase();
            let Some(&base_w) = clamped_weights.get(&lower) else {
                continue;
            };
            let w = if mouth_viseme_scale < 1.0 && Self::is_mutually_exclusive_mouth_viseme(&ch.name)
            {
                base_w * mouth_viseme_scale
            } else {
                base_w
            };

            active.insert(ch.name.clone(), w);
            let n = ch.vertex_indices.len().min(ch.position_deltas.len());
            let has_normal_deltas = ch.normal_deltas.len() >= n;

            for i in 0..n {
                let vi = ch.vertex_indices[i];
                if vi >= vert_count {
                    continue;
                }
                positions[vi] += ch.position_deltas[i] * w;
                if has_normal_deltas {
                    normals[vi] += ch.normal_deltas[i] * w;
                    touched_normal[vi] = true;
                }
            }
        }

        for i in 0..vert_count {
            if touched_normal[i] {
                let len_sq = normals[i].length_squared();
                if len_sq > 1e-8 && len_sq.is_finite() {
                    normals[i] /= len_sq.sqrt();
                }
            }
        }

        DeformedFacialMesh {
            positions,
            normals,
            active_channel_weights: active,
        }
    }

    /// Evaluates compiled MDL `mstudioflexrule_t` RPN bytecode against a map of
    /// `flexcontroller` name -> value, returning resolved `flexdesc` name -> weight.
    ///
    /// Controllers not present in `controller_values` default to `0.0` (clamped to `[min, max]`).
    /// When `archive.flex_rules` is empty, maps controller values directly onto matching
    /// `flex_descriptions` by case-insensitive name.
    pub fn evaluate_mdl_flex_rules(
        archive: &SourceMdlArchive,
        controller_values: &HashMap<String, f32>,
    ) -> HashMap<String, f32> {
        let input_ci: HashMap<String, f32> = controller_values
            .iter()
            .map(|(k, &v)| (k.to_ascii_lowercase(), if v.is_finite() { v } else { 0.0 }))
            .collect();

        // Resolve raw controller array clamped to each controller's declared [min, max] range
        let ctrl_vals: Vec<f32> = archive
            .flex_controllers
            .iter()
            .map(|fc| {
                let raw = input_ci
                    .get(&fc.name.to_ascii_lowercase())
                    .copied()
                    .unwrap_or(0.0);
                if fc.max >= fc.min {
                    raw.clamp(fc.min, fc.max)
                } else {
                    raw.clamp(fc.max, fc.min)
                }
            })
            .collect();

        let num_flexes = archive.flex_descriptions.len();
        let mut flex_weights = vec![0.0_f32; num_flexes];

        if archive.flex_rules.is_empty() {
            for (idx, desc_name) in archive.flex_descriptions.iter().enumerate() {
                if let Some(&v) = input_ci.get(&desc_name.to_ascii_lowercase()) {
                    flex_weights[idx] = v.clamp(0.0, 1.0);
                }
            }
        } else {
            let mut stack: Vec<f32> = Vec::with_capacity(32);
            for rule in &archive.flex_rules {
                if rule.flex < 0 || (rule.flex as usize) >= num_flexes {
                    continue;
                }
                stack.clear();
                for op in &rule.ops {
                    match op.op {
                        StudioFlexOp::CONST => stack.push(op.value),
                        StudioFlexOp::FETCH1 => {
                            let v = ctrl_vals
                                .get(op.index as usize)
                                .copied()
                                .unwrap_or(0.0);
                            stack.push(v);
                        }
                        StudioFlexOp::FETCH2 => {
                            let v = flex_weights
                                .get(op.index as usize)
                                .copied()
                                .unwrap_or(0.0);
                            stack.push(v);
                        }
                        StudioFlexOp::ADD => {
                            if stack.len() >= 2 {
                                let b = stack.pop().unwrap_or(0.0);
                                let a = stack.pop().unwrap_or(0.0);
                                stack.push(a + b);
                            }
                        }
                        StudioFlexOp::SUB => {
                            if stack.len() >= 2 {
                                let b = stack.pop().unwrap_or(0.0);
                                let a = stack.pop().unwrap_or(0.0);
                                stack.push(a - b);
                            }
                        }
                        StudioFlexOp::MUL => {
                            if stack.len() >= 2 {
                                let b = stack.pop().unwrap_or(0.0);
                                let a = stack.pop().unwrap_or(0.0);
                                stack.push(a * b);
                            }
                        }
                        StudioFlexOp::DIV => {
                            if stack.len() >= 2 {
                                let b = stack.pop().unwrap_or(0.0);
                                let a = stack.pop().unwrap_or(0.0);
                                stack.push(if b.abs() > 1e-6 { a / b } else { 0.0 });
                            }
                        }
                        StudioFlexOp::NEG => {
                            if let Some(top) = stack.last_mut() {
                                *top = -*top;
                            }
                        }
                        StudioFlexOp::MAX => {
                            if stack.len() >= 2 {
                                let b = stack.pop().unwrap_or(0.0);
                                let a = stack.pop().unwrap_or(0.0);
                                stack.push(a.max(b));
                            }
                        }
                        StudioFlexOp::MIN => {
                            if stack.len() >= 2 {
                                let b = stack.pop().unwrap_or(0.0);
                                let a = stack.pop().unwrap_or(0.0);
                                stack.push(a.min(b));
                            }
                        }
                        StudioFlexOp::TWO_WAY_0 => {
                            let c = ctrl_vals
                                .get(op.index as usize)
                                .copied()
                                .unwrap_or(0.0);
                            stack.push((1.0 - (c + 1.0).clamp(0.0, 1.0)).clamp(0.0, 1.0));
                        }
                        StudioFlexOp::TWO_WAY_1 => {
                            let c = ctrl_vals
                                .get(op.index as usize)
                                .copied()
                                .unwrap_or(0.0);
                            stack.push(c.clamp(0.0, 1.0));
                        }
                        StudioFlexOp::NWAY => {
                            if stack.len() >= 4 {
                                let v = ctrl_vals
                                    .get(op.index as usize)
                                    .copied()
                                    .unwrap_or(0.0);
                                let filter_ramp_w = stack.pop().unwrap_or(1.0);
                                let filter_ramp_z = stack.pop().unwrap_or(1.0);
                                let filter_ramp_y = stack.pop().unwrap_or(0.0);
                                let filter_ramp_x = stack.pop().unwrap_or(0.0);
                                let greater_than_x =
                                    remap_val_clamped(v, filter_ramp_x, filter_ramp_y, 0.0, 1.0);
                                let less_than_w =
                                    remap_val_clamped(v, filter_ramp_z, filter_ramp_w, 1.0, 0.0);
                                stack.push(greater_than_x.min(less_than_w));
                            }
                        }
                        StudioFlexOp::COMBO => {
                            let count = (op.index.max(0) as usize).min(stack.len());
                            let mut prod = 1.0_f32;
                            for _ in 0..count {
                                prod *= stack.pop().unwrap_or(0.0);
                            }
                            stack.push(prod);
                        }
                        StudioFlexOp::DOMINATE => {
                            let count = (op.index.max(0) as usize).min(stack.len());
                            let mut prod = 1.0_f32;
                            for _ in 0..count {
                                prod *= stack.pop().unwrap_or(0.0);
                            }
                            if let Some(top) = stack.last_mut() {
                                *top *= 1.0 - prod;
                            }
                        }
                        StudioFlexOp::DME_LOWER_EYELID => {
                            let close_lid_v = ctrl_vals
                                .get(op.index as usize)
                                .copied()
                                .unwrap_or(0.0)
                                .clamp(0.0, 1.0);
                            let multi = stack.pop().unwrap_or(0.0);
                            let _ = stack.pop();
                            let _ = stack.pop();
                            stack.push((1.0 - close_lid_v) * (1.0 - multi.clamp(0.0, 1.0)));
                        }
                        StudioFlexOp::DME_UPPER_EYELID => {
                            let close_lid_v = ctrl_vals
                                .get(op.index as usize)
                                .copied()
                                .unwrap_or(0.0)
                                .clamp(0.0, 1.0);
                            let multi = stack.pop().unwrap_or(0.0);
                            let _ = stack.pop();
                            let _ = stack.pop();
                            stack.push((1.0 - close_lid_v) * multi.clamp(0.0, 1.0));
                        }
                        _ => {}
                    }
                }
                let result = stack.last().copied().unwrap_or(0.0);
                flex_weights[rule.flex as usize] = if result.is_finite() { result } else { 0.0 };
            }
        }

        let mut out = HashMap::new();
        for (idx, w) in flex_weights.into_iter().enumerate() {
            if w.abs() > 1e-5 {
                if let Some(name) = archive.flex_descriptions.get(idx) {
                    if !name.is_empty() {
                        out.insert(name.clone(), w);
                    }
                }
            }
        }
        out
    }

    /// Evaluates compiled MDL flex controllers via [`Self::evaluate_mdl_flex_rules`] and applies
    /// the resulting vertex deltas onto `head_part`.
    pub fn evaluate_compiled_mdl(
        archive: &SourceMdlArchive,
        head_part: &RetargetedMeshPart,
        controller_values: &HashMap<String, f32>,
    ) -> DeformedFacialMesh {
        let flex_weights = Self::evaluate_mdl_flex_rules(archive, controller_values);
        Self::evaluate_custom(head_part, &flex_weights)
    }

    fn is_mutually_exclusive_mouth_viseme(channel_name: &str) -> bool {
        channel_name.eq_ignore_ascii_case("jaw_drop")
            || channel_name.eq_ignore_ascii_case("lip_part")
            || channel_name.eq_ignore_ascii_case("lip_funnel")
            || channel_name.eq_ignore_ascii_case("lip_pucker")
            || channel_name.eq_ignore_ascii_case("lip_stretch")
    }
}

#[inline]
fn remap_val_clamped(val: f32, a: f32, b: f32, c: f32, d: f32) -> f32 {
    if (a - b).abs() <= 1e-6 {
        return if val >= b { d } else { c };
    }
    let t = ((val - a) / (b - a)).clamp(0.0, 1.0);
    c + (d - c) * t
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::exporters::{RetargetedFlexChannel, RetargetedVertex};
    use crate::source_engine::{SourceMdlFlexController, SourceMdlFlexOp, SourceMdlFlexRule};

    fn make_test_head_part() -> RetargetedMeshPart {
        let v0 = RetargetedVertex {
            position: Vec3::new(0.0, 0.0, 60.0),
            normal: Vec3::new(0.0, -1.0, 0.0),
            ..Default::default()
        };
        let v1 = RetargetedVertex {
            position: Vec3::new(1.0, 0.0, 61.0),
            normal: Vec3::new(0.0, -1.0, 0.0),
            ..Default::default()
        };
        RetargetedMeshPart {
            name: "head".to_owned(),
            vertices: vec![v0, v1],
            flex_channels: vec![
                RetargetedFlexChannel {
                    name: "jaw_drop".to_owned(),
                    source_blend_shape_name: "vrc.v_aa".to_owned(),
                    vertex_indices: vec![0],
                    position_deltas: vec![Vec3::new(0.0, 0.0, -1.0)],
                    normal_deltas: vec![Vec3::new(0.0, 0.0, -0.5)],
                },
                RetargetedFlexChannel {
                    name: "lip_funnel".to_owned(),
                    source_blend_shape_name: "vrc.v_oh".to_owned(),
                    vertex_indices: vec![0],
                    position_deltas: vec![Vec3::new(0.0, -0.6, 0.0)],
                    normal_deltas: vec![Vec3::ZERO],
                },
                RetargetedFlexChannel {
                    name: "blink".to_owned(),
                    source_blend_shape_name: "Blink".to_owned(),
                    vertex_indices: vec![1],
                    position_deltas: vec![Vec3::new(0.0, 0.0, -0.4)],
                    normal_deltas: vec![Vec3::ZERO],
                },
                RetargetedFlexChannel {
                    name: "left_lid_closer".to_owned(),
                    source_blend_shape_name: "Blink_L".to_owned(),
                    vertex_indices: vec![1],
                    position_deltas: vec![Vec3::new(0.0, 0.0, -0.4)],
                    normal_deltas: vec![Vec3::ZERO],
                },
            ],
            ..Default::default()
        }
    }

    #[test]
    fn all_presets_have_non_empty_i18n_labels_in_all_four_languages() {
        for preset in FacialExpressionPreset::ALL {
            for lang in ResolvedLanguage::ALL {
                let label = FacialFlexPreviewer::get_display_name(preset, lang);
                assert!(
                    !label.trim().is_empty(),
                    "empty label for {preset:?} in {lang:?}"
                );
            }
            // English label must contain zero CJK characters
            let en = FacialFlexPreviewer::get_display_name(preset, ResolvedLanguage::En);
            assert!(
                en.chars().all(|c| (c as u32) < 0x3000),
                "English flex preset label has CJK chars: {en:?}"
            );
        }
    }

    #[test]
    fn preset_evaluation_deforms_vertices_and_avoids_double_blink() {
        let head = make_test_head_part();

        let speak = FacialFlexPreviewer::evaluate(&head, FacialExpressionPreset::SpeakAa, 1.0);
        assert!((speak.positions[0].z - 59.15).abs() < 1e-4);
        assert!((speak.normals[0].length() - 1.0).abs() < 1e-4);
        assert!((speak.active_channel_weights["jaw_drop"] - 0.85).abs() < 1e-5);

        // Unified "blink" present -> left_lid_closer should NOT double-apply!
        let blink = FacialFlexPreviewer::evaluate(&head, FacialExpressionPreset::Blink, 1.0);
        assert!(
            (blink.positions[1].z - 60.6).abs() < 1e-4,
            "expected single -0.4 blink delta, got z={}",
            blink.positions[1].z
        );
        assert!(blink.active_channel_weights.contains_key("blink"));
        assert!(!blink.active_channel_weights.contains_key("left_lid_closer"));
    }

    #[test]
    fn mutually_exclusive_mouth_visemes_normalize_sum_to_one() {
        let head = make_test_head_part();
        let custom = HashMap::from([
            ("jaw_drop".to_owned(), 0.8),
            ("lip_funnel".to_owned(), 0.8),
        ]);
        let deformed = FacialFlexPreviewer::evaluate_custom(&head, &custom);
        let w_jaw = deformed.active_channel_weights["jaw_drop"];
        let w_funnel = deformed.active_channel_weights["lip_funnel"];
        assert!((w_jaw + w_funnel - 1.0).abs() < 1e-5);
        assert!((w_jaw - 0.5).abs() < 1e-5);
        assert!((deformed.positions[0].z - 59.5).abs() < 1e-4);
        assert!((deformed.positions[0].y - (-0.3)).abs() < 1e-4);
    }

    #[test]
    fn compiled_mdl_flex_rules_evaluate_rpn_expressions() {
        // Minimal valid IDST v48 MDL header to construct a real SourceMdlArchive, then populate flex fields.
        let mut mdl = vec![0u8; 408];
        mdl[0..4].copy_from_slice(b"IDST");
        mdl[4..8].copy_from_slice(&48i32.to_le_bytes());
        let mdl_len = mdl.len() as i32;
        mdl[76..80].copy_from_slice(&mdl_len.to_le_bytes());
        let mut archive = SourceMdlArchive::parse(mdl, None).expect("parse minimal MDL");
        archive.flex_descriptions = vec!["jaw_drop".to_owned(), "blink".to_owned()];
        archive.flex_controllers = vec![
            SourceMdlFlexController {
                index: 0,
                kind: "phoneme".to_owned(),
                name: "jaw_drop".to_owned(),
                min: 0.0,
                max: 1.0,
            },
            SourceMdlFlexController {
                index: 1,
                kind: "eyelid".to_owned(),
                name: "blink".to_owned(),
                min: 0.0,
                max: 1.0,
            },
        ];
        // Rule 0: jaw_drop = FETCH1(0) * 0.5 + 0.25
        // Rule 1: blink = MIN(FETCH1(1), 0.75)
        archive.flex_rules = vec![
            SourceMdlFlexRule {
                flex: 0,
                ops: vec![
                    SourceMdlFlexOp { op: StudioFlexOp::FETCH1, index: 0, value: 0.0 },
                    SourceMdlFlexOp { op: StudioFlexOp::CONST, index: 0, value: 0.5 },
                    SourceMdlFlexOp { op: StudioFlexOp::MUL, index: 0, value: 0.0 },
                    SourceMdlFlexOp { op: StudioFlexOp::CONST, index: 0, value: 0.25 },
                    SourceMdlFlexOp { op: StudioFlexOp::ADD, index: 0, value: 0.0 },
                ],
            },
            SourceMdlFlexRule {
                flex: 1,
                ops: vec![
                    SourceMdlFlexOp { op: StudioFlexOp::FETCH1, index: 1, value: 0.0 },
                    SourceMdlFlexOp { op: StudioFlexOp::CONST, index: 0, value: 0.75 },
                    SourceMdlFlexOp { op: StudioFlexOp::MIN, index: 0, value: 0.0 },
                ],
            },
        ];

        let ctrl = HashMap::from([
            ("jaw_drop".to_owned(), 1.0),
            ("blink".to_owned(), 1.0),
        ]);
        let head = make_test_head_part();
        let deformed = FacialFlexPreviewer::evaluate_compiled_mdl(&archive, &head, &ctrl);
        assert!((deformed.active_channel_weights["jaw_drop"] - 0.75).abs() < 1e-5);
        assert!((deformed.active_channel_weights["blink"] - 0.75).abs() < 1e-5);
        assert!((deformed.positions[0].z - 59.25).abs() < 1e-4);
        assert!((deformed.positions[1].z - 60.7).abs() < 1e-4);
    }
}
