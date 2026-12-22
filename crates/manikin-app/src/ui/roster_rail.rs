//! Left persistent `256px` Preset CRUD & 8-Survivor Roster Slot Rail (Plan A).
//!
//! - Top card: Preset dropdown + unsaved dirty dot (`●`) + `New` / `Copy` / `Rename` / `Delete`
//!   + `Save to slot` actions, wired directly to `WorkspaceProfile` CRUD on `WorkbenchState`.
//! - Bottom list: 8-survivor roster matrix (`Nick`, `Rochelle`, `Coach`, `Ellis`, `Bill`,
//!   `Zoey`, `Louis`, `Francis`) with click-to-select, bound avatar subtitle, dirty dot, and
//!   trailing `×` unbind button.

use egui::{
    pos2, ComboBox, Frame, Margin, Rect, Rounding, ScrollArea, Sense, Stroke, TextEdit, Ui, Vec2,
};
use manikin_core::models::SurvivorId;
use manikin_i18n::TrKey;

use crate::state::WorkbenchState;
use crate::ui::app::StudioRenderTextures;
use crate::ui::theme::{
    draw_section_header, paint_film_grain_overlay, secondary_button, studio_card_frame,
    ACCENT_CRIMSON, ACCENT_CRIMSON_SOFT_BORDER, CARD_FILL, CARD_HOVER_FILL, FONT_SIZE_BODY,
    FONT_SIZE_SMALL, PANEL_FILL, SELECTION_FILL, STATUS_ERROR, STATUS_OK, STATUS_WARN,
    STROKE_HAIRLINE, STROKE_HOVER, STUDIO_ROUNDING, SURVIVOR_BAR_DEFAULT, TEXT_MUTED, TEXT_PRIMARY,
    TEXT_SECONDARY,
};

/// Width of the persistent left roster & preset rail in logical points.
pub const ROSTER_RAIL_WIDTH: f32 = 256.0;

/// Plan A canonical 8-survivor display order (L4D2 cast then L4D1 cast).
pub const PLAN_A_ROSTER_ORDER: [SurvivorId; 8] = [
    SurvivorId::Nick,
    SurvivorId::Rochelle,
    SurvivorId::Coach,
    SurvivorId::Ellis,
    SurvivorId::Bill,
    SurvivorId::Zoey,
    SurvivorId::Louis,
    SurvivorId::Francis,
];

/// Transient UI state for inline Preset renaming in the left rail.
#[derive(Debug, Clone, Default)]
pub struct RosterRailUiState {
    pub renaming_preset: bool,
    pub rename_buffer: String,
}

/// Renders the persistent `256px` left Preset + 8-Survivor Roster rail.
pub fn show_roster_rail(
    ctx: &egui::Context,
    wb: &mut WorkbenchState,
    textures: &StudioRenderTextures,
    ui_state: &mut RosterRailUiState,
) {
    let panel_frame = Frame {
        fill: PANEL_FILL,
        stroke: Stroke::new(1.0_f32, STROKE_HAIRLINE),
        inner_margin: Margin::symmetric(10.0, 8.0),
        outer_margin: Margin::ZERO,
        rounding: Rounding::ZERO,
        shadow: egui::epaint::Shadow::NONE,
    };

    egui::SidePanel::left("manikin_roster_rail")
        .exact_width(ROSTER_RAIL_WIDTH)
        .resizable(false)
        .frame(panel_frame)
        .show(ctx, |ui| {
            let panel_rect = ui.max_rect().expand2(Vec2::new(10.0, 8.0));
            paint_film_grain_overlay(ui.painter(), panel_rect, textures.film_grain, 1.0);

            ScrollArea::vertical()
                .id_salt("manikin_roster_rail_scroll")
                .auto_shrink([false, false])
                .scroll_bar_visibility(egui::scroll_area::ScrollBarVisibility::VisibleWhenNeeded)
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing = Vec2::new(6.0, 6.0);

                    draw_preset_crud_card(ui, wb, ui_state);
                    draw_survivor_slots_section(ui, wb);
                });
        });
}

fn draw_preset_crud_card(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    ui_state: &mut RosterRailUiState,
) {
    let any_dirty = wb.roster.slots.iter().any(|s| s.has_unsaved_changes);

    studio_card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(5.0, 5.0);

        // Header + dirty dot
        ui.horizontal(|ui| {
            draw_section_header(ui, wb.tr(TrKey::UiPresetSectionTitle));
        });

        // Preset selector dropdown + dirty indicator
        let mut selected_preset_id = wb.roster.active_preset_id.clone();
        let active_label = wb
            .roster
            .presets
            .iter()
            .find(|p| p.id.eq_ignore_ascii_case(&selected_preset_id))
            .map(|p| p.display_label())
            .unwrap_or_else(|| wb.roster.active_preset_name.clone());

        ui.horizontal(|ui| {
            let combo_w = if any_dirty {
                (ui.available_width() - 16.0).max(120.0)
            } else {
                ui.available_width()
            };
            ComboBox::from_id_salt("manikin_roster_preset_combo")
                .width(combo_w)
                .selected_text(active_label)
                .show_ui(ui, |ui| {
                    for preset in &wb.roster.presets {
                        ui.selectable_value(
                            &mut selected_preset_id,
                            preset.id.clone(),
                            preset.display_label(),
                        );
                    }
                });

            if any_dirty {
                let (dot_rect, resp) = ui.allocate_exact_size(Vec2::splat(8.0), Sense::hover());
                ui.painter()
                    .circle_filled(dot_rect.center(), 3.5, STATUS_WARN);
                resp.on_hover_text(wb.tr(TrKey::UiRosterUnsavedHint));
            }
        });

        if !selected_preset_id.eq_ignore_ascii_case(&wb.roster.active_preset_id) {
            ui_state.renaming_preset = false;
            wb.select_preset(&selected_preset_id);
        }

        // Inline rename editor when active
        if ui_state.renaming_preset {
            ui.add(
                TextEdit::singleline(&mut ui_state.rename_buffer)
                    .desired_width(ui.available_width()),
            );
            ui.columns(2, |cols| {
                cols[0].spacing_mut().button_padding = Vec2::new(4.0, 2.0);
                cols[1].spacing_mut().button_padding = Vec2::new(4.0, 2.0);
                if cols[0]
                    .add_sized(
                        [cols[0].available_width(), 22.0],
                        secondary_button(wb.tr(TrKey::UiPresetBtnConfirm)),
                    )
                    .clicked()
                {
                    if wb.rename_active_preset(&ui_state.rename_buffer) {
                        ui_state.renaming_preset = false;
                    }
                }
                if cols[1]
                    .add_sized(
                        [cols[1].available_width(), 22.0],
                        secondary_button(wb.tr(TrKey::UiPresetBtnCancel)),
                    )
                    .clicked()
                {
                    ui_state.renaming_preset = false;
                }
            });
        } else {
            // 2x2 compact Preset CRUD action buttons: New / Copy / Rename / Delete
            ui.columns(2, |cols| {
                cols[0].spacing_mut().button_padding = Vec2::new(4.0, 2.0);
                cols[1].spacing_mut().button_padding = Vec2::new(4.0, 2.0);
                if cols[0]
                    .add_sized(
                        [cols[0].available_width(), 22.0],
                        secondary_button(wb.tr(TrKey::UiPresetBtnNew)),
                    )
                    .clicked()
                {
                    wb.create_preset(None);
                }
                if cols[1]
                    .add_sized(
                        [cols[1].available_width(), 22.0],
                        secondary_button(wb.tr(TrKey::UiPresetBtnDuplicate)),
                    )
                    .clicked()
                {
                    wb.duplicate_active_preset();
                }
            });
            ui.columns(2, |cols| {
                cols[0].spacing_mut().button_padding = Vec2::new(4.0, 2.0);
                cols[1].spacing_mut().button_padding = Vec2::new(4.0, 2.0);
                if cols[0]
                    .add_sized(
                        [cols[0].available_width(), 22.0],
                        secondary_button(wb.tr(TrKey::UiPresetBtnRename)),
                    )
                    .clicked()
                {
                    ui_state.rename_buffer = wb.roster.active_preset_name.clone();
                    ui_state.renaming_preset = true;
                }
                if cols[1]
                    .add_sized(
                        [cols[1].available_width(), 22.0],
                        secondary_button(wb.tr(TrKey::UiPresetBtnDelete)),
                    )
                    .clicked()
                {
                    wb.delete_active_preset();
                }
            });
        }

        // Save current avatar + options to the active survivor slot
        let has_scene = wb.loaded_scene.is_some();
        let save_btn = secondary_button(wb.tr(TrKey::UiRosterSaveToSlot));
        if ui
            .add_enabled_ui(has_scene, |ui| {
                ui.add_sized([ui.available_width(), 24.0], save_btn)
            })
            .inner
            .clicked()
        {
            wb.bind_current_scene_to_active_survivor();
        }
    });
}

fn draw_survivor_slots_section(ui: &mut Ui, wb: &mut WorkbenchState) {
    let bound_count = wb.roster.bound_count();
    let title = format!("{} ({bound_count}/8)", wb.tr(TrKey::UiRosterSectionTitle));
    draw_section_header(ui, &title);

    let mut select_target: Option<SurvivorId> = None;
    let mut unbind_target: Option<SurvivorId> = None;

    for survivor in PLAN_A_ROSTER_ORDER {
        let slot = wb.roster.slot(survivor).clone();
        let is_active = wb.active_survivor == survivor;
        let is_bound = slot.is_bound;
        let is_dirty = slot.has_unsaved_changes;
        let subtitle = slot
            .compact_avatar_label()
            .unwrap_or_else(|| wb.tr(TrKey::UiRosterUnbound).to_owned());

        let row_w = ui.available_width();
        let row_h = 38.0;
        let (rect, response) = ui.allocate_exact_size(Vec2::new(row_w, row_h), Sense::click());

        let fill = if is_active {
            SELECTION_FILL
        } else if response.hovered() {
            CARD_HOVER_FILL
        } else {
            CARD_FILL
        };
        let border = if is_active {
            ACCENT_CRIMSON_SOFT_BORDER
        } else if response.hovered() {
            STROKE_HOVER
        } else {
            STROKE_HAIRLINE
        };
        let left_bar_color = if is_active {
            ACCENT_CRIMSON
        } else if is_bound {
            STATUS_OK
        } else {
            SURVIVOR_BAR_DEFAULT
        };

        let painter = ui.painter();
        painter.rect_filled(rect, Rounding::same(STUDIO_ROUNDING), fill);
        painter.rect_stroke(
            rect,
            Rounding::same(STUDIO_ROUNDING),
            Stroke::new(1.0_f32, border),
        );

        let left_bar = Rect::from_min_max(
            pos2(rect.min.x, rect.min.y + 1.0),
            pos2(rect.min.x + 3.0, rect.max.y - 1.0),
        );
        painter.rect_filled(left_bar, Rounding::ZERO, left_bar_color);

        // Survivor display name (top line)
        painter.text(
            pos2(rect.min.x + 11.0, rect.min.y + 11.0),
            egui::Align2::LEFT_CENTER,
            survivor.display_name(),
            egui::FontId::proportional(FONT_SIZE_BODY),
            if is_active {
                TEXT_PRIMARY
            } else {
                TEXT_SECONDARY
            },
        );

        // Bound avatar name or Unassigned subtitle (bottom line)
        painter.text(
            pos2(rect.min.x + 11.0, rect.min.y + 27.0),
            egui::Align2::LEFT_CENTER,
            &subtitle,
            egui::FontId::proportional(FONT_SIZE_SMALL),
            if is_bound { STATUS_OK } else { TEXT_MUTED },
        );

        // Dirty indicator dot
        if is_dirty {
            let dot_x = if is_bound {
                rect.max.x - 32.0
            } else {
                rect.max.x - 14.0
            };
            painter.circle_filled(pos2(dot_x, rect.center().y), 3.5, STATUS_WARN);
        }

        // Trailing × unbind button for bound slots
        let mut clicked_unbind = false;
        if is_bound {
            let clear_rect = Rect::from_center_size(
                pos2(rect.max.x - 14.0, rect.center().y),
                Vec2::splat(20.0),
            );
            let clear_id = ui.make_persistent_id(("roster_slot_unbind", survivor as u8));
            let clear_resp = ui.interact(clear_rect, clear_id, Sense::click());
            let x_color = if clear_resp.hovered() {
                STATUS_ERROR
            } else {
                TEXT_MUTED
            };
            painter.text(
                clear_rect.center(),
                egui::Align2::CENTER_CENTER,
                "x",
                egui::FontId::proportional(FONT_SIZE_SMALL),
                x_color,
            );
            if clear_resp.clicked() {
                clicked_unbind = true;
                unbind_target = Some(survivor);
            }
        }

        if response.clicked() && !clicked_unbind && !is_active {
            select_target = Some(survivor);
        }
    }

    if let Some(target) = unbind_target {
        wb.unbind_survivor(target);
    } else if let Some(target) = select_target {
        wb.select_survivor(target);
    }
}
