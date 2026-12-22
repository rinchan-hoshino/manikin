//! L4D2 Safe-Room / Movie-Poster Patina UI theme for `egui` 0.29.
//!
//! Pairs a weathered olive-charcoal B-movie poster chrome shell (`#101110` / `#171816` / `#1F201D`,
//! aged poster cream `#EBE4D4`, L4D2 Campaign Crimson `#C62822`, safe-room amber `#D4942A`, HUD
//! green `#4D9E5C`, procedural tileable `128×128` 35mm film-grain overlay, and crisp `2.0px`
//! industrial corners) with a strictly color-pure neutral `#141516` 3D viewport stage.

use egui::epaint::Shadow;
use egui::style::{Selection, WidgetVisuals, Widgets};
use egui::{
    pos2, Align2, Button, Color32, ColorImage, FontFamily, FontId, Frame, Margin, Pos2, Rect,
    Response, RichText, Rounding, Sense, Stroke, Style, TextStyle, TextureFilter, TextureHandle,
    TextureId, TextureOptions, TextureWrapMode, Ui, Vec2, Visuals,
};

// --- Color-Pure Neutral 3D Stage Tokens (Zero Tint Contamination) ---

/// Color-pure neutral 3D viewport sky top stop (`#161718`).
pub const SKY_TOP: Color32 = Color32::from_rgb(0x16, 0x17, 0x18);
/// Color-pure neutral 3D viewport sky bottom / clear stop (`#141516`).
pub const SKY_BOTTOM: Color32 = Color32::from_rgb(0x14, 0x15, 0x16);
/// Delicate `1px` warm-ash inner border framing the neutral 3D stage (`rgba(235, 228, 212, 0.08)`).
pub const VIEWPORT_FRAME_ASH: Color32 = Color32::from_rgba_premultiplied(18, 18, 17, 20);

// --- L4D2 Safe-Room Olive-Charcoal Surface Palette ---

/// Deep canvas / recessed input / well surface (`#101110`).
pub const EXTREME_BG: Color32 = Color32::from_rgb(0x10, 0x11, 0x10);
/// Weathered olive-charcoal dock, header, sidebar, and footer panel surface (`#171816`).
pub const PANEL_FILL: Color32 = Color32::from_rgb(0x17, 0x18, 0x16);
/// Elevated card / survivor HUD strip / grouped container surface (`#1F201D`).
pub const CARD_FILL: Color32 = Color32::from_rgb(0x1F, 0x20, 0x1D);
/// Hovered card / interactive surface (`#282A25`).
pub const CARD_HOVER_FILL: Color32 = Color32::from_rgb(0x28, 0x2A, 0x25);
/// Safe-room notice / modal card surface (`#191A18`).
pub const NOTICE_CARD_FILL: Color32 = Color32::from_rgb(0x19, 0x1A, 0x18);

// --- Structural Worn Hairline & Active Strokes ---

/// Default `1px` worn structural border (`#32332D`).
pub const STROKE_HAIRLINE: Color32 = Color32::from_rgb(0x32, 0x33, 0x2D);
/// Strong / hovered / focused border (`#4C4A42`).
pub const STROKE_HOVER: Color32 = Color32::from_rgb(0x4C, 0x4A, 0x42);
/// Safe-room notice card border (`#424038`).
pub const NOTICE_CARD_BORDER: Color32 = Color32::from_rgb(0x42, 0x40, 0x38);
/// Default / unmodified survivor left-edge indicator bar (`#3C3D37`).
pub const SURVIVOR_BAR_DEFAULT: Color32 = Color32::from_rgb(0x3C, 0x3D, 0x37);

// --- Signature L4D2 Campaign Crimson & Action Accents ---

/// Signature L4D2 Campaign Crimson accent (`#C62822`).
pub const ACCENT_CRIMSON: Color32 = Color32::from_rgb(0xC6, 0x28, 0x22);
/// Campaign Crimson hover fill (`#DC362F`).
pub const ACCENT_CRIMSON_HOVER: Color32 = Color32::from_rgb(0xDC, 0x36, 0x2F);
/// Campaign Crimson pressed/active fill (`#9E1F1A`).
pub const ACCENT_CRIMSON_ACTIVE: Color32 = Color32::from_rgb(0x9E, 0x1F, 0x1A);
/// Soft Campaign Crimson tint fill (`rgba(198, 40, 34, 0.16)`).
pub const ACCENT_CRIMSON_SOFT_FILL: Color32 = Color32::from_rgba_premultiplied(32, 6, 5, 41);
/// Soft Campaign Crimson active border (`rgba(198, 40, 34, 0.55)`).
pub const ACCENT_CRIMSON_SOFT_BORDER: Color32 = Color32::from_rgba_premultiplied(109, 22, 19, 140);

/// Primary action button fill (`Export VPK`, `Select L4D2 Folder`, etc.) (`#C62822`).
pub const PRIMARY_BTN_FILL: Color32 = ACCENT_CRIMSON;
/// Primary action button hover fill (`#DC362F`).
pub const PRIMARY_BTN_HOVER: Color32 = ACCENT_CRIMSON_HOVER;
/// Primary action button label color — aged movie-poster cream (`#EBE4D4`).
pub const PRIMARY_BTN_TEXT: Color32 = Color32::from_rgb(0xEB, 0xE4, 0xD4);
/// Subtle `1px` top bevel highlight on solid crimson primary CTAs (`rgba(255, 255, 255, 0.12)`).
pub const PRIMARY_BTN_TOP_BEVEL: Color32 = Color32::from_rgba_premultiplied(31, 31, 31, 31);
/// Secondary action button fill (`#232521`).
pub const SECONDARY_BTN_FILL: Color32 = Color32::from_rgb(0x23, 0x25, 0x21);
/// Secondary action button `1px` worn stroke (`#3C3D36`).
pub const SECONDARY_BTN_STROKE: Color32 = Color32::from_rgb(0x3C, 0x3D, 0x36);
/// Active selection fill (blended dark campaign crimson over weathered charcoal, `#39201D`).
pub const SELECTION_FILL: Color32 = Color32::from_rgb(0x39, 0x20, 0x1D);

// --- Semantic Status Tokens ---

/// L4D2 Survivor HUD healthy / OK / loaded status color (`#4D9E5C`).
pub const STATUS_OK: Color32 = Color32::from_rgb(0x4D, 0x9E, 0x5C);
/// Safe-room caution / warning / dirty badge status color (`#D4942A`).
pub const STATUS_WARN: Color32 = Color32::from_rgb(0xD4, 0x94, 0x2A);
/// Error / conflict / blocked status color (warm crimson `#E04F48`).
pub const STATUS_ERROR: Color32 = Color32::from_rgb(0xE0, 0x4F, 0x48);

// --- Aged Poster Ink Hierarchy ---

/// Primary readable foreground ink — aged movie-poster cream (`#EBE4D4`).
pub const TEXT_PRIMARY: Color32 = Color32::from_rgb(0xEB, 0xE4, 0xD4);
/// Notice body muted-cream ink (`#B5AEA0`).
pub const TEXT_BODY_WARM: Color32 = Color32::from_rgb(0xB5, 0xAE, 0xA0);
/// Secondary label / metadata ink — dusty khaki-ash (`#A0998A`).
pub const TEXT_SECONDARY: Color32 = Color32::from_rgb(0xA0, 0x99, 0x8A);
/// Muted / faded stencil / disabled ink (`#6D685E`).
pub const TEXT_MUTED: Color32 = Color32::from_rgb(0x6D, 0x68, 0x5E);

// --- Strict Industrial Geometry & 3-Tier Typography Constants ---

/// Sharp utilitarian corner radius applied uniformly (`2.0px`).
pub const STUDIO_ROUNDING: f32 = 2.0;
/// Outer panel margin (`10.0px`).
pub const STUDIO_PANEL_MARGIN: f32 = 10.0;
/// Control spacing (`6.0px`).
pub const STUDIO_ITEM_SPACING: f32 = 6.0;

/// Tier 1: Section & window headings (`18.0pt`).
pub const FONT_SIZE_HEADING: f32 = 18.0;
/// Tier 2: Body copy and button labels (`14.0pt`).
pub const FONT_SIZE_BODY: f32 = 14.0;
/// Tier 3: Compact metadata, badges, and monospace logs (`12.5pt`).
pub const FONT_SIZE_SMALL: f32 = 12.5;

/// Tile dimension in pixels for the procedural 35mm film-grain texture (`128×128`).
pub const FILM_GRAIN_TILE_SIZE: usize = 128;

/// Normalized RGBA float clear color corresponding to [`PANEL_FILL`] (`#171816`).
pub const PANEL_CLEAR_COLOR_F32: [f32; 4] = [
    0x17 as f32 / 255.0,
    0x18 as f32 / 255.0,
    0x16 as f32 / 255.0,
    1.0,
];

/// Generates a deterministic, seamlessly tileable `128×128` 35mm film-grain RGBA [`ColorImage`]
/// in warm newsprint (`#EBE2CE`) + fine silver-halide micro-specks at subtle `4%–6%` opacity.
pub fn generate_film_grain_image() -> ColorImage {
    let size = FILM_GRAIN_TILE_SIZE;
    let mut pixels = Vec::with_capacity(size * size * 4);

    for y in 0..size {
        for x in 0..size {
            // Deterministic 2D hash + subtle 2x2 wrap-around blend for organic 35mm grain.
            let h0 = hash_2d(x as u32, y as u32, 0x4C34_4432);
            let h1 = hash_2d(((x + 1) % size) as u32, y as u32, 0x5341_4645);
            let h2 = hash_2d(x as u32, ((y + 1) % size) as u32, 0x524F_4F4D);

            let n0 = h0 & 0xFF;
            let n1 = h1 & 0xFF;
            let n2 = h2 & 0xFF;
            let mixed = (n0 * 5 + n1 * 2 + n2) / 8;

            if mixed >= 128 {
                // Warm newsprint grain highlight (#EBE2CE), calibrated for sRGB blending so
                // perceived patina stays whisper-subtle (~4%–6% visual contrast, never noisy).
                let intensity = mixed - 128; // 0..=127
                let alpha = (1 + (intensity * 4) / 127) as u8;
                pixels.extend_from_slice(&[0xEB, 0xE2, 0xCE, alpha]);
            } else {
                // Subtle dark silver-halide grain pit, alpha 1..=6.
                let intensity = 127 - mixed; // 0..=127
                let alpha = (1 + (intensity * 5) / 127) as u8;
                pixels.extend_from_slice(&[0x08, 0x08, 0x07, alpha]);
            }
        }
    }

    ColorImage::from_rgba_unmultiplied([size, size], &pixels)
}

#[inline]
fn hash_2d(x: u32, y: u32, seed: u32) -> u32 {
    let mut v = x
        .wrapping_mul(0x27D4_EB2D)
        .wrapping_add(y.wrapping_mul(0x1656_67B1))
        .wrapping_add(seed);
    v ^= v >> 15;
    v = v.wrapping_mul(0x85EB_CA6B);
    v ^= v >> 13;
    v = v.wrapping_mul(0xC2B2_AE35);
    v ^ (v >> 16)
}

/// Uploads the procedural `128×128` 35mm film-grain texture once with `TextureWrapMode::Repeat`
/// and `TextureFilter::Linear`.
pub fn load_film_grain_texture(ctx: &egui::Context) -> TextureHandle {
    let options = TextureOptions {
        magnification: TextureFilter::Linear,
        minification: TextureFilter::Linear,
        wrap_mode: TextureWrapMode::Repeat,
        mipmap_mode: None,
    };
    ctx.load_texture("manikin_l4d2_film_grain", generate_film_grain_image(), options)
}

/// Paints the tiled `128×128` 35mm film-grain texture softly across a chrome surface `rect`.
/// NEVER call this over the center 3D viewport pixels.
pub fn paint_film_grain_overlay(
    painter: &egui::Painter,
    rect: Rect,
    grain_tex: Option<TextureId>,
    opacity_scale: f32,
) {
    let Some(tex_id) = grain_tex else {
        return;
    };
    if !rect.is_positive() {
        return;
    }
    let tile = FILM_GRAIN_TILE_SIZE as f32;
    let uv = Rect::from_min_max(
        Pos2::ZERO,
        pos2(rect.width() / tile, rect.height() / tile),
    );
    let alpha = (opacity_scale.clamp(0.0, 1.0) * 255.0).round() as u8;
    painter.image(tex_id, rect, uv, Color32::from_white_alpha(alpha));
}

/// Constructs the complete L4D2 Safe-Room / Movie-Poster Patina [`egui::Style`].
pub fn build_klab_studio_style() -> Style {
    let rounding = Rounding::same(STUDIO_ROUNDING);

    let mut visuals = Visuals::dark();
    visuals.dark_mode = true;
    visuals.override_text_color = Some(TEXT_PRIMARY);
    visuals.panel_fill = PANEL_FILL;
    visuals.window_fill = CARD_FILL;
    visuals.faint_bg_color = CARD_FILL;
    visuals.extreme_bg_color = EXTREME_BG;
    visuals.code_bg_color = EXTREME_BG;
    visuals.hyperlink_color = STATUS_WARN;
    visuals.warn_fg_color = STATUS_WARN;
    visuals.error_fg_color = STATUS_ERROR;

    visuals.window_rounding = rounding;
    visuals.window_stroke = Stroke::new(1.0_f32, STROKE_HAIRLINE);
    visuals.window_shadow = Shadow::NONE;
    visuals.popup_shadow = Shadow::NONE;
    visuals.menu_rounding = rounding;
    visuals.resize_corner_size = 8.0;
    visuals.clip_rect_margin = 2.0;
    visuals.button_frame = true;
    visuals.collapsing_header_frame = true;
    visuals.indent_has_left_vline = true;
    visuals.striped = false;

    visuals.selection = Selection {
        bg_fill: SELECTION_FILL,
        stroke: Stroke::new(1.0_f32, ACCENT_CRIMSON),
    };

    visuals.widgets = Widgets {
        noninteractive: WidgetVisuals {
            bg_fill: PANEL_FILL,
            weak_bg_fill: CARD_FILL,
            bg_stroke: Stroke::new(1.0_f32, STROKE_HAIRLINE),
            rounding,
            fg_stroke: Stroke::new(1.0_f32, TEXT_PRIMARY),
            expansion: 0.0,
        },
        inactive: WidgetVisuals {
            bg_fill: SECONDARY_BTN_FILL,
            weak_bg_fill: SECONDARY_BTN_FILL,
            bg_stroke: Stroke::new(1.0_f32, SECONDARY_BTN_STROKE),
            rounding,
            fg_stroke: Stroke::new(1.0_f32, TEXT_PRIMARY),
            expansion: 0.0,
        },
        hovered: WidgetVisuals {
            bg_fill: CARD_HOVER_FILL,
            weak_bg_fill: CARD_HOVER_FILL,
            bg_stroke: Stroke::new(1.0_f32, STROKE_HOVER),
            rounding,
            fg_stroke: Stroke::new(1.0_f32, PRIMARY_BTN_TEXT),
            expansion: 0.0,
        },
        active: WidgetVisuals {
            bg_fill: SELECTION_FILL,
            weak_bg_fill: SELECTION_FILL,
            bg_stroke: Stroke::new(1.0_f32, ACCENT_CRIMSON),
            rounding,
            fg_stroke: Stroke::new(1.0_f32, PRIMARY_BTN_TEXT),
            expansion: 0.0,
        },
        open: WidgetVisuals {
            bg_fill: CARD_FILL,
            weak_bg_fill: CARD_FILL,
            bg_stroke: Stroke::new(1.0_f32, ACCENT_CRIMSON),
            rounding,
            fg_stroke: Stroke::new(1.0_f32, TEXT_PRIMARY),
            expansion: 0.0,
        },
    };

    let mut style = Style {
        visuals,
        ..Style::default()
    };

    // Strict 3-tier typography: Heading (18.0), Body/Button (14.0), Small/Monospace (12.5).
    style.text_styles.insert(
        TextStyle::Heading,
        FontId::new(FONT_SIZE_HEADING, FontFamily::Proportional),
    );
    style.text_styles.insert(
        TextStyle::Body,
        FontId::new(FONT_SIZE_BODY, FontFamily::Proportional),
    );
    style.text_styles.insert(
        TextStyle::Button,
        FontId::new(FONT_SIZE_BODY, FontFamily::Proportional),
    );
    style.text_styles.insert(
        TextStyle::Small,
        FontId::new(FONT_SIZE_SMALL, FontFamily::Proportional),
    );
    style.text_styles.insert(
        TextStyle::Monospace,
        FontId::new(FONT_SIZE_SMALL, FontFamily::Monospace),
    );

    // Compact industrial spacing & flat borders.
    style.spacing.item_spacing = Vec2::splat(STUDIO_ITEM_SPACING);
    style.spacing.window_margin = Margin::same(STUDIO_PANEL_MARGIN);
    style.spacing.menu_margin = Margin::same(6.0);
    style.spacing.button_padding = Vec2::new(10.0, 5.0);
    style.spacing.interact_size = Vec2::new(40.0, 26.0);
    style.spacing.indent = 14.0;
    style.spacing.combo_width = 180.0;
    style.spacing.slider_width = 140.0;
    style.spacing.scroll.bar_width = 6.0;
    style.spacing.scroll.bar_inner_margin = 3.0;
    style.spacing.scroll.bar_outer_margin = 2.0;

    style
}

/// Applies the L4D2 Safe-Room / Movie-Poster Patina theme to an [`egui::Context`].
pub fn apply_klab_studio_theme(ctx: &egui::Context) {
    ctx.set_style(build_klab_studio_style());
}

/// Returns a flat weathered dock panel [`Frame`] (`#171816`, `10px` inner margin, `1px` `#32332D`).
pub fn studio_panel_frame() -> Frame {
    Frame::none()
        .fill(PANEL_FILL)
        .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
        .rounding(Rounding::ZERO)
        .inner_margin(Margin::same(STUDIO_PANEL_MARGIN))
}

/// Returns a flat weathered card container [`Frame`] (`#1F201D`, `2px` corners, `1px` `#32332D`).
pub fn studio_card_frame() -> Frame {
    Frame::none()
        .fill(CARD_FILL)
        .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
        .rounding(Rounding::same(STUDIO_ROUNDING))
        .inner_margin(Margin::same(8.0))
}

/// Renders a tracked section header prefixed with a crisp `2px × 10px` Campaign Crimson marker bar
/// and accompanied by a `1px` weathered divider rule (`#32332D`).
pub fn draw_section_header(ui: &mut Ui, title: &str) {
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = 6.0;
        let (bar_rect, _) = ui.allocate_exact_size(Vec2::new(2.0, 12.0), Sense::hover());
        let marker = Rect::from_center_size(bar_rect.center(), Vec2::new(2.0, 10.0));
        ui.painter().rect_filled(marker, Rounding::ZERO, ACCENT_CRIMSON);
        ui.label(
            RichText::new(title)
                .size(FONT_SIZE_BODY)
                .strong()
                .color(TEXT_PRIMARY),
        );
    });
    let rule_w = ui.available_width().max(1.0);
    let (rule_rect, _) = ui.allocate_exact_size(Vec2::new(rule_w, 5.0), Sense::hover());
    let y = rule_rect.center().y;
    ui.painter().line_segment(
        [pos2(rule_rect.min.x, y), pos2(rule_rect.max.x, y)],
        Stroke::new(1.0_f32, STROKE_HAIRLINE),
    );
    ui.add_space(2.0);
}

/// Builds a primary Campaign Crimson action button (`#C62822` fill, `#EBE4D4` bold text, `2px` rounding).
pub fn primary_button(label: impl Into<String>) -> Button<'static> {
    Button::new(RichText::new(label.into()).strong().color(PRIMARY_BTN_TEXT))
        .fill(PRIMARY_BTN_FILL)
        .stroke(Stroke::new(1.0_f32, ACCENT_CRIMSON_HOVER))
        .rounding(Rounding::same(STUDIO_ROUNDING))
}

/// Renders a Campaign Crimson primary CTA button (`#C62822`, hover `#DC362F`, active `#9E1F1A`,
/// bold `#EBE4D4` text, `2px` radius, and a subtle `1px` top bevel highlight).
pub fn add_primary_cta_button(ui: &mut Ui, size: Vec2, label: &str) -> Response {
    let font_id = FontId::proportional(FONT_SIZE_BODY);
    let text_galley = ui.painter().layout_no_wrap(
        label.to_owned(),
        font_id.clone(),
        PRIMARY_BTN_TEXT,
    );
    let desired = Vec2::new(
        size.x.max(text_galley.size().x + 24.0),
        size.y.max(28.0),
    );
    let (rect, response) = ui.allocate_exact_size(desired, Sense::click());
    let enabled = ui.is_enabled();

    let (fill, border, text_color) = if !enabled {
        (
            Color32::from_rgb(0x4E, 0x22, 0x20),
            Color32::from_rgb(0x5F, 0x2A, 0x28),
            TEXT_MUTED,
        )
    } else if response.is_pointer_button_down_on() {
        (ACCENT_CRIMSON_ACTIVE, ACCENT_CRIMSON, PRIMARY_BTN_TEXT)
    } else if response.hovered() {
        (ACCENT_CRIMSON_HOVER, Color32::from_rgb(0xE8, 0x52, 0x4A), PRIMARY_BTN_TEXT)
    } else {
        (PRIMARY_BTN_FILL, Color32::from_rgb(0xA6, 0x22, 0x1D), PRIMARY_BTN_TEXT)
    };

    let p = ui.painter();
    p.rect_filled(rect, Rounding::same(STUDIO_ROUNDING), fill);
    p.rect_stroke(rect, Rounding::same(STUDIO_ROUNDING), Stroke::new(1.0_f32, border));

    // Subtle 1px top bevel highlight (no plastic gloss gradient)
    if enabled {
        let bevel_y = rect.min.y + 1.0;
        p.line_segment(
            [pos2(rect.min.x + 1.5, bevel_y), pos2(rect.max.x - 1.5, bevel_y)],
            Stroke::new(1.0_f32, PRIMARY_BTN_TOP_BEVEL),
        );
    }

    p.text(
        rect.center(),
        Align2::CENTER_CENTER,
        label,
        font_id,
        text_color,
    );

    response
}

/// Builds a secondary weathered action button (`#232521` fill, `1px` `#3C3D36` worn stroke, `2px` rounding).
pub fn secondary_button(label: impl Into<String>) -> Button<'static> {
    Button::new(RichText::new(label.into()).color(TEXT_PRIMARY))
        .fill(SECONDARY_BTN_FILL)
        .stroke(Stroke::new(1.0_f32, SECONDARY_BTN_STROKE))
        .rounding(Rounding::same(STUDIO_ROUNDING))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn l4d2_saferoom_theme_enforces_exact_tokens_rounding_and_three_font_tiers() {
        let ctx = egui::Context::default();
        apply_klab_studio_theme(&ctx);
        let style = ctx.style();

        // Exact L4D2 Safe-Room olive-charcoal surface colors & crimson accents
        assert_eq!(style.visuals.panel_fill, Color32::from_rgb(0x17, 0x18, 0x16));
        assert_eq!(
            style.visuals.faint_bg_color,
            Color32::from_rgb(0x1F, 0x20, 0x1D)
        );
        assert_eq!(
            style.visuals.extreme_bg_color,
            Color32::from_rgb(0x10, 0x11, 0x10)
        );
        assert_eq!(
            style.visuals.window_stroke.color,
            Color32::from_rgb(0x32, 0x33, 0x2D)
        );
        assert_eq!(
            style.visuals.widgets.hovered.bg_stroke.color,
            Color32::from_rgb(0x4C, 0x4A, 0x42)
        );
        assert_eq!(
            style.visuals.widgets.active.bg_stroke.color,
            Color32::from_rgb(0xC6, 0x28, 0x22)
        );
        assert_eq!(style.visuals.warn_fg_color, STATUS_WARN);
        assert_eq!(style.visuals.error_fg_color, STATUS_ERROR);

        // Neutral 3D viewport sky purity (zero green/brown/red/blue cast)
        assert_eq!(SKY_BOTTOM, Color32::from_rgb(0x14, 0x15, 0x16));
        assert_eq!(SKY_TOP, Color32::from_rgb(0x16, 0x17, 0x18));

        // Zero shadows & sharp 2.0px rounding everywhere
        let expected_rounding = Rounding::same(2.0);
        assert_eq!(style.visuals.window_shadow, Shadow::NONE);
        assert_eq!(style.visuals.popup_shadow, Shadow::NONE);
        assert_eq!(style.visuals.window_rounding, expected_rounding);
        assert_eq!(style.visuals.menu_rounding, expected_rounding);
        assert_eq!(
            style.visuals.widgets.noninteractive.rounding,
            expected_rounding
        );
        assert_eq!(style.visuals.widgets.inactive.rounding, expected_rounding);
        assert_eq!(style.visuals.widgets.hovered.rounding, expected_rounding);
        assert_eq!(style.visuals.widgets.active.rounding, expected_rounding);
        assert_eq!(style.visuals.widgets.open.rounding, expected_rounding);

        // Strict 3-tier typography
        assert_eq!(style.text_styles[&TextStyle::Heading].size, 18.0);
        assert_eq!(style.text_styles[&TextStyle::Body].size, 14.0);
        assert_eq!(style.text_styles[&TextStyle::Button].size, 14.0);
        assert_eq!(style.text_styles[&TextStyle::Small].size, 12.5);
        assert_eq!(style.text_styles[&TextStyle::Monospace].size, 12.5);
    }

    #[test]
    fn procedural_film_grain_is_deterministic_128x128_and_low_opacity() {
        let img_a = generate_film_grain_image();
        let img_b = generate_film_grain_image();
        assert_eq!(img_a.size, [128, 128]);
        assert_eq!(img_a.pixels, img_b.pixels);

        let max_alpha = img_a.pixels.iter().map(|c| c.a()).max().unwrap_or(0);
        let min_alpha = img_a.pixels.iter().map(|c| c.a()).min().unwrap_or(255);
        assert!(max_alpha <= 8, "grain opacity too heavy: {max_alpha}");
        assert!(min_alpha >= 1 && max_alpha > min_alpha, "grain has no variation");
    }
}
