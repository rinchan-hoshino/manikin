//! Center Maximized Color-Pure Neutral 3D Stage Panel (Plan A):
//! - ZERO top/bottom redundant chrome bars (eliminates old 2-row toolbar & bodygroup bar).
//! - Top-left floating translucent chips:
//!   1. Quick persona switcher (`3P` / `1P` / `Lobby` / `Incap`)
//!   2. Real-time geometry health readout (`Bones X/124`, `L4N X/31`, `tris`) — ZERO user-blaming
//!      A-pose red warning banners.
//! - Conditional `56px` bottom playback bar ONLY in `WorkspaceMode::Preview3D` (Play/Pause,
//!   `FrameScrubber` slider + readout, playback speed `0.1x / 0.25x / 0.5x / 1.0x`).
//! - In all other 4 modes (`Assembly`, `Portrait`, `Voice`, `Export`), the neutral `#141516` 3D
//!   stage occupies 100% of the vertical height.

use std::collections::BTreeSet;
use std::path::Path;

use egui::{
    pos2, Align2, Area, Color32, Frame, Id, Margin, Mesh, Order, Pos2, Rect, RichText, Rounding,
    Sense, Shape, Slider, Stroke, Ui, Vec2,
};
use manikin_core::models::{PartExportMode, RetargetOptions};
use manikin_i18n::{tr_fmt, TrKey};

use crate::state::{ViewPersona, WorkbenchState, WorkspaceMode};
use crate::ui::app::{StudioAction, StudioRenderTextures};
use crate::ui::theme::{
    add_primary_cta_button, paint_film_grain_overlay, secondary_button, ACCENT_CRIMSON,
    ACCENT_CRIMSON_SOFT_BORDER, CARD_FILL, FONT_SIZE_HEADING, FONT_SIZE_SMALL, NOTICE_CARD_BORDER,
    NOTICE_CARD_FILL, PANEL_FILL, PRIMARY_BTN_TEXT, SELECTION_FILL, SKY_BOTTOM, SKY_TOP,
    STATUS_OK, STATUS_WARN, STROKE_HAIRLINE, STUDIO_ROUNDING, TEXT_BODY_WARM, TEXT_MUTED,
    TEXT_PRIMARY, TEXT_SECONDARY, VIEWPORT_FRAME_ASH,
};

/// Height of the conditional Preview3D bottom playback strip in logical points.
pub const PLAYBACK_BAR_HEIGHT: f32 = 56.0;

/// Result returned from rendering the 3D viewport panel each frame.
#[derive(Debug, Clone, Copy, Default)]
pub struct ViewportPanelOutput {
    /// Physical/logical size of the 3D viewport canvas rect so the wgpu renderer can match it.
    pub viewport_rect_points: Option<Rect>,
    /// Whether the user interacted with the camera or playback this frame (triggers immediate redraw).
    pub camera_interacted: bool,
}

/// Renders the center maximized 3D viewport stage with top-left floating chips and conditional
/// `56px` Preview3D playback bar.
pub fn show_viewport_panel(
    ctx: &egui::Context,
    wb: &mut WorkbenchState,
    textures: &StudioRenderTextures,
    animation_playing: &mut bool,
    actions: &mut Vec<StudioAction>,
) -> ViewportPanelOutput {
    let mut output = ViewportPanelOutput::default();

    let central_frame = Frame {
        fill: SKY_BOTTOM,
        stroke: Stroke::NONE,
        inner_margin: Margin::ZERO,
        outer_margin: Margin::ZERO,
        rounding: Rounding::ZERO,
        shadow: egui::epaint::Shadow::NONE,
    };

    egui::CentralPanel::default()
        .frame(central_frame)
        .show(ctx, |ui| {
            let show_playback_bar = wb.workspace_mode == WorkspaceMode::Preview3D;
            let reserved_bottom = if show_playback_bar {
                PLAYBACK_BAR_HEIGHT
            } else {
                0.0
            };
            let canvas_h = (ui.available_height() - reserved_bottom).max(120.0);
            let canvas_size = Vec2::new(ui.available_width().max(120.0), canvas_h);

            let (rect, response) = ui.allocate_exact_size(canvas_size, Sense::click_and_drag());
            output.viewport_rect_points = Some(rect);

            // Render live wgpu neutral 3D stage texture when available, or neutral #141516 backdrop.
            // ZERO film-grain or color tint is ever painted over the 3D pixels.
            if let Some(tex_id) = textures.viewport_texture {
                let mut child_ui = ui.new_child(egui::UiBuilder::new().max_rect(rect));
                child_ui.add(egui::Image::from_texture(egui::load::SizedTexture::new(
                    tex_id,
                    rect.size(),
                )));
            } else {
                paint_neutral_stage_backdrop(ui.painter(), rect);
            }

            // Delicate outer perimeter edge vignette (<= 6% fade) + crisp 1px warm-ash inner border
            paint_viewport_perimeter_frame(ui.painter(), rect);

            // Top-left floating translucent chips (quick persona toggle + live health telemetry)
            if draw_floating_stage_chips(ctx, rect, wb) {
                output.camera_interacted = true;
            }

            let show_1p_missing_card =
                wb.viewport.is_first_person() && !wb.has_valid_l4d2_1p();

            if show_1p_missing_card {
                if draw_1p_missing_l4d2_card(ctx, rect, wb, textures, actions) {
                    output.camera_interacted = true;
                }
            } else if !wb.viewport.state.has_model() {
                ui.painter().text(
                    rect.center(),
                    Align2::CENTER_CENTER,
                    wb.tr(TrKey::UiViewportEmptyHint),
                    egui::FontId::proportional(13.0),
                    TEXT_MUTED,
                );
            }

            // Mouse orbit / pan / zoom forwarding to OrbitCamera (non-1P modes)
            if !wb.viewport.is_first_person() {
                if response.dragged_by(egui::PointerButton::Primary) {
                    let d = response.drag_delta();
                    if d != Vec2::ZERO {
                        wb.viewport.state.camera.orbit_drag(d.x, d.y);
                        output.camera_interacted = true;
                    }
                } else if response.dragged_by(egui::PointerButton::Secondary)
                    || response.dragged_by(egui::PointerButton::Middle)
                {
                    let d = response.drag_delta();
                    if d != Vec2::ZERO {
                        wb.viewport.state.camera.pan_drag(d.x, d.y);
                        output.camera_interacted = true;
                    }
                }

                if response.hovered() {
                    let scroll_y = ui.input(|i| i.raw_scroll_delta.y);
                    if scroll_y.abs() > 0.01 {
                        wb.viewport.state.camera.zoom_wheel(scroll_y / 40.0);
                        output.camera_interacted = true;
                    }
                }
            }

            // Conditional 56px Preview3D playback control bar
            if show_playback_bar {
                if draw_preview_playback_bar(ui, wb, textures, animation_playing) {
                    output.camera_interacted = true;
                }
            }
        });

    output
}

fn draw_floating_stage_chips(
    ctx: &egui::Context,
    viewport_rect: Rect,
    wb: &mut WorkbenchState,
) -> bool {
    let mut interacted = false;
    let chip_bg = Color32::from_rgba_unmultiplied(0x17, 0x18, 0x16, 212);

    Area::new(Id::new("manikin_stage_floating_chips"))
        .order(Order::Middle)
        .fixed_pos(viewport_rect.min + Vec2::new(10.0, 10.0))
        .constrain_to(viewport_rect.shrink(6.0))
        .show(ctx, |ui| {
            ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

            // Row 1: Quick persona toggle chips (3P / 1P / Lobby / Incap)
            Frame::none()
                .fill(chip_bg)
                .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
                .rounding(Rounding::same(STUDIO_ROUNDING))
                .inner_margin(Margin::symmetric(5.0, 3.0))
                .show(ui, |ui| {
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 3.0;
                        for (persona, key) in [
                            (ViewPersona::ThirdPerson3P, TrKey::UiPersona3p),
                            (ViewPersona::FirstPerson1P, TrKey::UiPersona1p),
                            (ViewPersona::Lobby, TrKey::UiPersonaLobby),
                            (ViewPersona::Incap, TrKey::UiPersonaIncap),
                        ] {
                            let active = wb.preview.persona == persona
                                && (persona.is_first_person() == wb.viewport.is_first_person());
                            let btn = egui::Button::new(
                                RichText::new(wb.tr(key))
                                    .size(FONT_SIZE_SMALL)
                                    .strong()
                                    .color(if active {
                                        PRIMARY_BTN_TEXT
                                    } else {
                                        TEXT_SECONDARY
                                    }),
                            )
                            .fill(if active {
                                ACCENT_CRIMSON
                            } else {
                                Color32::TRANSPARENT
                            })
                            .stroke(if active {
                                Stroke::new(1.0_f32, ACCENT_CRIMSON_SOFT_BORDER)
                            } else {
                                Stroke::NONE
                            })
                            .rounding(Rounding::same(STUDIO_ROUNDING))
                            .min_size(Vec2::new(0.0, 20.0));

                            if ui
                                .add(btn)
                                .on_hover_text(wb.tr(TrKey::UiTipPersonaSwitch))
                                .clicked()
                                && !active
                            {
                                wb.set_view_persona(persona);
                                interacted = true;
                            }
                        }
                    });
                });

            // Row 2: Live geometry health chip (Bones X/124, L4N X/31, triangles) — zero A-pose red alarms
            let (bones_used, l4n_used, total_tris) = compute_live_health_metrics(wb);
            Frame::none()
                .fill(chip_bg)
                .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
                .rounding(Rounding::same(STUDIO_ROUNDING))
                .inner_margin(Margin::symmetric(7.0, 3.0))
                .show(ui, |ui| {
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 8.0;
                        let (dot_rect, _) =
                            ui.allocate_exact_size(Vec2::splat(6.0), Sense::hover());
                        let health_color = if bones_used > 124
                            || l4n_used > RetargetOptions::MAX_L4N_BODYGROUPS
                        {
                            STATUS_WARN
                        } else if wb.viewport.state.has_model() {
                            STATUS_OK
                        } else {
                            TEXT_MUTED
                        };
                        ui.painter()
                            .circle_filled(dot_rect.center(), 3.0, health_color);

                        let bones_s = bones_used.to_string();
                        let limit_s = "124";
                        let bones_label = tr_fmt(
                            wb.resolved_language,
                            TrKey::UiChipBonesFmt,
                            &[("used", &bones_s), ("limit", limit_s)],
                        );
                        ui.label(
                            RichText::new(bones_label)
                                .size(FONT_SIZE_SMALL)
                                .color(if bones_used > 124 {
                                    STATUS_WARN
                                } else {
                                    TEXT_PRIMARY
                                }),
                        );

                        let l4n_s = l4n_used.to_string();
                        let l4n_limit = RetargetOptions::MAX_L4N_BODYGROUPS.to_string();
                        let l4n_label = tr_fmt(
                            wb.resolved_language,
                            TrKey::UiChipL4nFmt,
                            &[("used", &l4n_s), ("limit", &l4n_limit)],
                        );
                        ui.label(
                            RichText::new(l4n_label)
                                .size(FONT_SIZE_SMALL)
                                .color(if l4n_used > RetargetOptions::MAX_L4N_BODYGROUPS {
                                    STATUS_WARN
                                } else {
                                    TEXT_SECONDARY
                                }),
                        );

                        let tris_s = format_compact_tri_count(total_tris);
                        let tris_label = tr_fmt(
                            wb.resolved_language,
                            TrKey::UiChipTrisFmt,
                            &[("tris", &tris_s)],
                        );
                        ui.label(
                            RichText::new(tris_label)
                                .size(FONT_SIZE_SMALL)
                                .color(TEXT_SECONDARY),
                        );
                    });
                });
        });

    interacted
}

fn compute_live_health_metrics(wb: &WorkbenchState) -> (usize, usize, usize) {
    let bones = wb
        .viewport
        .state
        .preview_data
        .as_ref()
        .and_then(|d| d.retargeted_model.as_ref())
        .map(|m| m.proportion_skeleton.len())
        .or_else(|| wb.loaded_scene.as_ref().map(|s| s.bones.len()))
        .unwrap_or(0);

    let mut l4n_groups: BTreeSet<String> = BTreeSet::new();
    for (part_name, mode) in &wb.options.part_modes {
        if *mode == PartExportMode::BodygroupToggle {
            let group = wb
                .options
                .part_bodygroup_groups
                .get(part_name)
                .map(|s| s.trim())
                .filter(|s| !s.is_empty())
                .unwrap_or(part_name.as_str());
            l4n_groups.insert(group.to_ascii_lowercase());
        }
    }

    let tris = wb
        .viewport
        .state
        .preview_data
        .as_ref()
        .and_then(|d| d.retargeted_model.as_ref())
        .map(|m| {
            m.mesh_parts
                .iter()
                .map(|p| p.vertices.len() / 3)
                .sum::<usize>()
        })
        .filter(|&t| t > 0)
        .or_else(|| {
            wb.inspect_result
                .as_ref()
                .map(|r| r.total_triangles)
                .filter(|&t| t > 0)
        })
        .or_else(|| wb.loaded_scene.as_ref().map(|s| s.total_triangles()))
        .unwrap_or(0);

    (bones, l4n_groups.len(), tris)
}

pub(crate) fn format_compact_tri_count(tris: usize) -> String {
    if tris < 1_000 {
        tris.to_string()
    } else {
        format!("{:.1}k", tris as f64 / 1_000.0)
    }
}

fn draw_preview_playback_bar(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    textures: &StudioRenderTextures,
    animation_playing: &mut bool,
) -> bool {
    let mut interacted = false;
    let bar_frame = Frame {
        fill: PANEL_FILL,
        stroke: Stroke::new(1.0_f32, STROKE_HAIRLINE),
        inner_margin: Margin::symmetric(12.0, 8.0),
        outer_margin: Margin::ZERO,
        rounding: Rounding::ZERO,
        shadow: egui::epaint::Shadow::NONE,
    };

    bar_frame.show(ui, |ui| {
        ui.set_height((PLAYBACK_BAR_HEIGHT - 16.0).max(32.0));
        ui.set_width(ui.available_width());
        let bar_rect = ui.max_rect().expand2(Vec2::new(12.0, 8.0));
        paint_film_grain_overlay(ui.painter(), bar_rect, textures.film_grain, 1.0);

        ui.horizontal_centered(|ui| {
            ui.spacing_mut().item_spacing.x = 8.0;

            let playing = *animation_playing;
            let play_label = if playing {
                wb.tr(TrKey::ViewportPauseAnimation)
            } else {
                wb.tr(TrKey::ViewportPlayAnimation)
            };
            let play_btn = egui::Button::new(
                RichText::new(play_label)
                    .size(FONT_SIZE_SMALL)
                    .strong()
                    .color(if playing { TEXT_PRIMARY } else { TEXT_SECONDARY }),
            )
            .fill(if playing { SELECTION_FILL } else { CARD_FILL })
            .stroke(Stroke::new(
                1.0_f32,
                if playing {
                    STATUS_WARN
                } else {
                    STROKE_HAIRLINE
                },
            ))
            .rounding(Rounding::same(STUDIO_ROUNDING))
            .min_size(Vec2::new(64.0, 28.0));

            if ui.add(play_btn).clicked() {
                *animation_playing = !*animation_playing;
                wb.preview.set_playing(*animation_playing);
                interacted = true;
            }

            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                ui.add_space(4.0);

                // Playback speed selector pills (placed right-to-left so 1.0x is never clipped)
                for &(speed, label) in &[
                    (1.0_f32, "1.0x"),
                    (0.5_f32, "0.5x"),
                    (0.25_f32, "0.25x"),
                    (0.1_f32, "0.1x"),
                ] {
                    let active = (wb.preview.playback_speed - speed).abs() < 0.02;
                    let btn = egui::Button::new(
                        RichText::new(label)
                            .size(FONT_SIZE_SMALL)
                            .color(if active { TEXT_PRIMARY } else { TEXT_SECONDARY }),
                    )
                    .fill(if active { SELECTION_FILL } else { CARD_FILL })
                    .stroke(Stroke::new(
                        1.0_f32,
                        if active {
                            STATUS_WARN
                        } else {
                            STROKE_HAIRLINE
                        },
                    ))
                    .rounding(Rounding::same(STUDIO_ROUNDING))
                    .min_size(Vec2::new(36.0, 24.0));

                    if ui.add(btn).clicked() {
                        wb.preview.set_playback_speed(speed);
                        interacted = true;
                    }
                }

                ui.separator();

                let frame_text = if let Some(entry) = wb.preview.active_sequence_entry() {
                    let total_f = entry.frame_count.max(1);
                    let cur_f = ((wb.preview.frame_scrubber * (total_f.saturating_sub(1) as f32))
                        .round() as i32)
                        .clamp(0, total_f);
                    format!("{cur_f:03}/{total_f:03}")
                } else {
                    format!("{:03}%", (wb.preview.frame_scrubber * 100.0).round() as i32)
                };
                ui.label(
                    RichText::new(frame_text)
                        .monospace()
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_SECONDARY),
                );

                // FrameScrubber slider occupies the remaining width
                let mut scrubber = wb.preview.frame_scrubber;
                let slider_w = (ui.available_width() - 6.0).max(60.0);
                ui.spacing_mut().slider_width = slider_w;
                if ui
                    .add(
                        Slider::new(&mut scrubber, 0.0..=1.0)
                            .step_by(0.005)
                            .show_value(false),
                    )
                    .changed()
                {
                    *animation_playing = false;
                    wb.preview.set_playing(false);
                    wb.preview.set_frame_scrubber(scrubber);
                    wb.viewport.mark_pose_dirty();
                    interacted = true;
                }
            });
        });
    });

    interacted
}

/// Renders a strictly color-neutral `#161718` -> `#141516` fallback studio backdrop when no
/// live `wgpu` viewport texture is attached yet (zero green/brown/red/blue tint).
fn paint_neutral_stage_backdrop(painter: &egui::Painter, rect: Rect) {
    let mut mesh = Mesh::default();
    mesh.colored_vertex(pos2(rect.min.x, rect.min.y), SKY_TOP);
    mesh.colored_vertex(pos2(rect.max.x, rect.min.y), SKY_TOP);
    mesh.colored_vertex(pos2(rect.max.x, rect.max.y), SKY_BOTTOM);
    mesh.colored_vertex(pos2(rect.min.x, rect.max.y), SKY_BOTTOM);
    mesh.add_triangle(0, 1, 2);
    mesh.add_triangle(0, 2, 3);
    painter.add(Shape::mesh(mesh));

    // Subtle neutral horizon guide line (no blue tint).
    let horizon_y = rect.min.y + rect.height() * 0.68;
    painter.line_segment(
        [
            Pos2::new(rect.min.x + 24.0, horizon_y),
            Pos2::new(rect.max.x - 24.0, horizon_y),
        ],
        Stroke::new(1.0_f32, Color32::from_rgba_unmultiplied(0xEB, 0xE4, 0xD4, 16)),
    );
}

/// Paints ONLY a delicate outer perimeter edge vignette (`<= 6%` black fade) and a crisp `1px`
/// warm-ash inner border around the 3D stage, leaving the interior 3D pixels 100% color-pure.
fn paint_viewport_perimeter_frame(painter: &egui::Painter, rect: Rect) {
    let inset = 18.0_f32.min(rect.width() * 0.15).min(rect.height() * 0.15);
    if inset > 1.0 {
        let edge = Color32::from_rgba_unmultiplied(0, 0, 0, 14); // ~5.5% pure black fade
        let clear = Color32::TRANSPARENT;

        let inner = rect.shrink(inset);
        let mut mesh = Mesh::default();

        mesh.colored_vertex(pos2(rect.min.x, rect.min.y), edge);
        mesh.colored_vertex(pos2(rect.max.x, rect.min.y), edge);
        mesh.colored_vertex(pos2(rect.max.x, rect.max.y), edge);
        mesh.colored_vertex(pos2(rect.min.x, rect.max.y), edge);
        mesh.colored_vertex(pos2(inner.min.x, inner.min.y), clear);
        mesh.colored_vertex(pos2(inner.max.x, inner.min.y), clear);
        mesh.colored_vertex(pos2(inner.max.x, inner.max.y), clear);
        mesh.colored_vertex(pos2(inner.min.x, inner.max.y), clear);

        for (o0, o1, i1, i0) in [
            (0u32, 1u32, 5u32, 4u32),
            (1, 2, 6, 5),
            (2, 3, 7, 6),
            (3, 0, 4, 7),
        ] {
            mesh.add_triangle(o0, o1, i1);
            mesh.add_triangle(o0, i1, i0);
        }
        painter.add(Shape::mesh(mesh));
    }

    painter.rect_stroke(
        rect.shrink(0.5),
        Rounding::ZERO,
        Stroke::new(1.0_f32, VIEWPORT_FRAME_ASH),
    );
}

/// Renders the centered L4D2 Safe-Room Stencil Notice Card when local L4D2 assets are absent.
fn draw_1p_missing_l4d2_card(
    ctx: &egui::Context,
    viewport_rect: Rect,
    wb: &mut WorkbenchState,
    textures: &StudioRenderTextures,
    actions: &mut Vec<StudioAction>,
) -> bool {
    let mut interacted = false;
    let card_width = (viewport_rect.width() - 32.0).clamp(280.0, 464.0);
    let inner_width = (card_width - 48.0).max(220.0);

    let card_frame = Frame::none()
        .fill(NOTICE_CARD_FILL)
        .stroke(Stroke::new(1.0_f32, NOTICE_CARD_BORDER))
        .rounding(Rounding::same(STUDIO_ROUNDING))
        .inner_margin(Margin {
            left: 24.0,
            right: 24.0,
            top: 24.0,
            bottom: 22.0,
        });

    Area::new(Id::new("manikin_1p_missing_l4d2_card"))
        .pivot(Align2::CENTER_CENTER)
        .fixed_pos(viewport_rect.center())
        .constrain_to(viewport_rect.shrink(12.0))
        .show(ctx, |ui| {
            let prepared = card_frame.show(ui, |ui| {
                ui.set_width(inner_width);
                ui.spacing_mut().item_spacing.y = 0.0;

                ui.add_space(4.0);

                ui.label(
                    RichText::new(wb.tr(TrKey::UiViewport1pMissingEyebrow))
                        .size(11.5)
                        .strong()
                        .color(STATUS_WARN),
                );
                ui.add_space(6.0);

                ui.label(
                    RichText::new(wb.tr(TrKey::UiViewport1pMissingTitle))
                        .size(FONT_SIZE_HEADING)
                        .strong()
                        .color(TEXT_PRIMARY),
                );
                ui.add_space(10.0);

                ui.add(
                    egui::Label::new(
                        RichText::new(wb.tr(TrKey::UiViewport1pMissingBody))
                            .size(13.5)
                            .color(TEXT_BODY_WARM),
                    )
                    .wrap(),
                );

                if let Some(custom_dir) = wb.custom_l4d2_root.as_deref() {
                    ui.add_space(12.0);
                    let warn_frame = Frame::none()
                        .fill(Color32::from_rgba_unmultiplied(0xD4, 0x94, 0x2A, 20))
                        .stroke(Stroke::new(
                            1.0_f32,
                            Color32::from_rgba_unmultiplied(0xD4, 0x94, 0x2A, 78),
                        ))
                        .rounding(Rounding::same(STUDIO_ROUNDING))
                        .inner_margin(Margin::symmetric(10.0, 7.0));
                    warn_frame.show(ui, |ui| {
                        ui.set_width(ui.available_width());
                        let notice = format!(
                            "{} {}",
                            wb.tr(TrKey::UiViewport1pMissingInvalidDirPrefix),
                            truncate_path_for_notice(custom_dir, 42)
                        );
                        ui.add(
                            egui::Label::new(
                                RichText::new(notice)
                                    .size(FONT_SIZE_SMALL)
                                    .color(STATUS_WARN),
                            )
                            .truncate(),
                        )
                        .on_hover_text(custom_dir.display().to_string());
                    });
                }

                ui.add_space(18.0);

                ui.horizontal_wrapped(|ui| {
                    ui.spacing_mut().item_spacing = Vec2::new(8.0, 6.0);
                    if add_primary_cta_button(
                        ui,
                        Vec2::new(0.0, 32.0),
                        wb.tr(TrKey::UiViewport1pMissingLocateBtn),
                    )
                    .clicked()
                    {
                        actions.push(StudioAction::BrowseCustomL4d2RootDialog);
                    }
                    if ui
                        .add(
                            secondary_button(wb.tr(TrKey::UiViewport1pMissingBack3pBtn))
                                .min_size(Vec2::new(0.0, 32.0)),
                        )
                        .clicked()
                    {
                        wb.set_view_persona(ViewPersona::ThirdPerson3P);
                        interacted = true;
                    }
                });
            });

            let card_rect = prepared.response.rect;
            let p = ui.painter();
            paint_film_grain_overlay(p, card_rect.shrink(1.0), textures.film_grain, 1.0);

            let top_crimson = Rect::from_min_max(
                pos2(card_rect.min.x, card_rect.min.y),
                pos2(card_rect.max.x, card_rect.min.y + 3.0),
            );
            p.rect_filled(top_crimson, Rounding::ZERO, ACCENT_CRIMSON);

            let trim_rect = Rect::from_min_max(
                pos2(card_rect.min.x + 1.0, card_rect.min.y + 3.0),
                pos2(card_rect.max.x - 1.0, card_rect.min.y + 9.0),
            );
            p.rect_filled(
                trim_rect,
                Rounding::ZERO,
                Color32::from_rgb(0x13, 0x14, 0x12),
            );

            let trim_painter = p.with_clip_rect(trim_rect);
            let tick_color = Color32::from_rgba_unmultiplied(0xD4, 0x94, 0x2A, 68);
            let step = 12.0_f32;
            let mut x = trim_rect.min.x - 8.0;
            while x < trim_rect.max.x + 8.0 {
                trim_painter.line_segment(
                    [pos2(x, trim_rect.max.y), pos2(x + 6.0, trim_rect.min.y)],
                    Stroke::new(2.0_f32, tick_color),
                );
                x += step;
            }
            p.line_segment(
                [
                    pos2(card_rect.min.x + 1.0, trim_rect.max.y),
                    pos2(card_rect.max.x - 1.0, trim_rect.max.y),
                ],
                Stroke::new(1.0_f32, STROKE_HAIRLINE),
            );
        });

    interacted
}

fn truncate_path_for_notice(path: &Path, max_chars: usize) -> String {
    let raw = path.display().to_string();
    let count = raw.chars().count();
    if count <= max_chars || max_chars < 10 {
        return raw;
    }
    let head = (max_chars - 1) / 2;
    let tail = max_chars - 1 - head;
    let prefix: String = raw.chars().take(head).collect();
    let suffix: String = raw.chars().skip(count.saturating_sub(tail)).collect();
    format!("{prefix}...{suffix}")
}

#[cfg(test)]
mod tests {
    use super::format_compact_tri_count;

    #[test]
    fn format_compact_tri_count_handles_small_and_large_counts() {
        assert_eq!(format_compact_tri_count(0), "0");
        assert_eq!(format_compact_tri_count(17), "17");
        assert_eq!(format_compact_tri_count(999), "999");
        assert_eq!(format_compact_tri_count(1_000), "1.0k");
        assert_eq!(format_compact_tri_count(48_230), "48.2k");
        assert_eq!(format_compact_tri_count(125_680), "125.7k");
    }
}
