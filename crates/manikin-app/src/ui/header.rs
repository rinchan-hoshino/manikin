//! Top 48px Plan A Single-Row Mode Bar:
//! - Left: Open Unity Project button + auto-importing Unity avatar selector + silent sync status
//!   (ZERO `.manikin`/`.manikin.zip` buttons and ZERO explicit manual Bake button)
//! - Center: 5-mode segmented workspace switcher (`1 Assembly` .. `5 Export`)
//! - Right: Language selector + Update status badge + Amber `Export VPK` primary CTA.

use egui::{
    pos2, Align, Color32, ComboBox, Frame, Layout, Margin, Rect, RichText, Rounding, Sense, Stroke,
    Ui, Vec2,
};
use manikin_i18n::{TrKey, UiLanguage};

use crate::state::{UpdaterUiState, WorkbenchState, WorkspaceMode};
use crate::ui::app::{StudioAction, StudioRenderTextures};
use crate::ui::theme::{
    paint_film_grain_overlay, secondary_button, ACCENT_CRIMSON, CARD_FILL, EXTREME_BG,
    FONT_SIZE_BODY, FONT_SIZE_SMALL, PANEL_FILL, PRIMARY_BTN_TEXT, SELECTION_FILL, STATUS_OK,
    STATUS_WARN, STROKE_HAIRLINE, STUDIO_ROUNDING, TEXT_MUTED, TEXT_PRIMARY, TEXT_SECONDARY,
};

/// Height of the top studio header bar in logical points.
pub const HEADER_HEIGHT: f32 = 48.0;

/// Safe-room amber CTA text ink for high contrast over `#D4942A`.
const AMBER_BTN_TEXT: Color32 = Color32::from_rgb(0x14, 0x15, 0x13);

/// Renders the 48px single-row Plan A header bar and appends any triggered user actions.
pub fn show_header(
    ctx: &egui::Context,
    wb: &mut WorkbenchState,
    textures: &StudioRenderTextures,
    selected_unity_avatar_idx: &mut usize,
    actions: &mut Vec<StudioAction>,
) {
    let frame = Frame {
        fill: PANEL_FILL,
        stroke: Stroke::new(1.0_f32, STROKE_HAIRLINE),
        inner_margin: Margin::symmetric(12.0, 6.0),
        outer_margin: Margin::ZERO,
        rounding: Rounding::ZERO,
        shadow: egui::epaint::Shadow::NONE,
    };

    egui::TopBottomPanel::top("manikin_studio_header")
        .exact_height(HEADER_HEIGHT)
        .resizable(false)
        .frame(frame)
        .show(ctx, |ui| {
            let panel_rect = ui.max_rect().expand2(Vec2::new(12.0, 6.0));
            paint_film_grain_overlay(ui.painter(), panel_rect, textures.film_grain, 1.0);

            ui.horizontal_centered(|ui| {
                ui.spacing_mut().item_spacing = Vec2::new(8.0, 0.0);

                // 1. Left: Compact brand slash + Open Unity Project + Avatar dropdown + silent sync status
                draw_left_unity_controls(ui, wb, selected_unity_avatar_idx, actions);

                ui.separator();

                // 2. Center: 5-mode segmented workspace switcher
                draw_workspace_mode_bar(ui, wb);

                // 3. Right: Amber Export VPK + Update pill + Language selector
                ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                    ui.spacing_mut().item_spacing = Vec2::new(6.0, 0.0);

                    draw_amber_export_cta(ui, wb, actions);
                    draw_updater_control(ui, wb, actions);
                    draw_language_selector(ui, wb);
                });
            });
        });
}

fn draw_left_unity_controls(
    ui: &mut Ui,
    wb: &WorkbenchState,
    selected_unity_avatar_idx: &mut usize,
    actions: &mut Vec<StudioAction>,
) {
    // Crisp 3px × 18px Campaign Crimson vertical slash
    let (slash_rect, _) = ui.allocate_exact_size(Vec2::new(4.0, 20.0), Sense::hover());
    let bar = Rect::from_center_size(slash_rect.center(), Vec2::new(3.0, 18.0));
    ui.painter()
        .rect_filled(bar, Rounding::ZERO, ACCENT_CRIMSON);

    ui.label(
        RichText::new("MANIKIN")
            .size(FONT_SIZE_BODY)
            .strong()
            .color(TEXT_PRIMARY),
    );

    // Open Unity Project button (sole desktop source entry; zero .manikin buttons)
    let open_btn = secondary_button(wb.tr(TrKey::UiHeaderOpenUnityProject))
        .min_size(Vec2::new(0.0, 26.0));
    if ui.add_enabled(!wb.is_busy, open_btn).clicked() {
        actions.push(StudioAction::OpenUnityProjectDialog);
    }

    // Unity project avatar dropdown (auto-imports on selection, zero manual Bake button)
    if !wb.unity_project_avatars.is_empty() {
        if *selected_unity_avatar_idx >= wb.unity_project_avatars.len() {
            *selected_unity_avatar_idx = 0;
        }
        let prev_idx = *selected_unity_avatar_idx;
        let current_label = compact_label(&wb.unity_project_avatars[prev_idx].name, 16);
        ComboBox::from_id_salt("manikin_header_unity_avatar_combo")
            .width(136.0)
            .selected_text(current_label)
            .show_ui(ui, |ui| {
                for (idx, item) in wb.unity_project_avatars.iter().enumerate() {
                    ui.selectable_value(selected_unity_avatar_idx, idx, &item.name);
                }
            });
        if *selected_unity_avatar_idx != prev_idx {
            let entry_id = wb.unity_project_avatars[*selected_unity_avatar_idx].entry_id();
            actions.push(StudioAction::ImportSelectedUnityAvatar(entry_id));
        }
    } else if let Some(scene) = wb.loaded_scene.as_ref() {
        let badge_name = compact_label(&scene.name, 16);
        Frame::none()
            .fill(CARD_FILL)
            .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
            .rounding(Rounding::same(STUDIO_ROUNDING))
            .inner_margin(Margin::symmetric(7.0, 3.0))
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 5.0;
                    let (dot_rect, _) = ui.allocate_exact_size(Vec2::splat(6.0), Sense::hover());
                    ui.painter()
                        .rect_filled(dot_rect, Rounding::ZERO, STATUS_OK);
                    ui.label(
                        RichText::new(badge_name)
                            .size(FONT_SIZE_SMALL)
                            .color(TEXT_PRIMARY),
                    );
                });
            });
    } else {
        ui.label(
            RichText::new(wb.tr(TrKey::UiHeaderAvatarPlaceholder))
                .size(FONT_SIZE_SMALL)
                .color(TEXT_MUTED),
        );
    }

    // Silent background sync/bake status indicator (lightweight, non-blocking)
    if wb.is_busy {
        Frame::none()
            .fill(CARD_FILL)
            .stroke(Stroke::new(1.0_f32, STATUS_WARN))
            .rounding(Rounding::same(STUDIO_ROUNDING))
            .inner_margin(Margin::symmetric(6.0, 2.0))
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 4.0;
                    let (dot_rect, _) = ui.allocate_exact_size(Vec2::splat(6.0), Sense::hover());
                    ui.painter()
                        .rect_filled(dot_rect, Rounding::ZERO, STATUS_WARN);
                    let label = if wb.progress_percent > 0 {
                        format!(
                            "{} {}%",
                            wb.tr(TrKey::UiHeaderSilentBaking),
                            wb.progress_percent.clamp(0, 100)
                        )
                    } else {
                        wb.tr(TrKey::UiHeaderSilentBaking).to_owned()
                    };
                    ui.label(
                        RichText::new(label)
                            .size(FONT_SIZE_SMALL)
                            .color(STATUS_WARN),
                    );
                });
            });
    }
}

fn draw_workspace_mode_bar(ui: &mut Ui, wb: &mut WorkbenchState) {
    let tray_frame = Frame::none()
        .fill(EXTREME_BG)
        .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
        .rounding(Rounding::same(STUDIO_ROUNDING))
        .inner_margin(Margin::same(2.0));

    tray_frame.show(ui, |ui| {
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 2.0;

            for mode in WorkspaceMode::ALL {
                let active = wb.workspace_mode == mode;
                let text_label = format!("{} {}", mode.badge_number(), wb.tr(mode.tr_key()));
                let text = if active {
                    RichText::new(text_label)
                        .size(FONT_SIZE_SMALL)
                        .strong()
                        .color(PRIMARY_BTN_TEXT)
                } else {
                    RichText::new(text_label)
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_SECONDARY)
                };
                let btn = egui::Button::new(text)
                    .fill(if active {
                        SELECTION_FILL
                    } else {
                        Color32::TRANSPARENT
                    })
                    .stroke(if active {
                        Stroke::new(1.0_f32, STATUS_WARN)
                    } else {
                        Stroke::NONE
                    })
                    .rounding(Rounding::same(STUDIO_ROUNDING))
                    .min_size(Vec2::new(0.0, 24.0));

                let resp = ui.add(btn);
                if active {
                    let bar = Rect::from_min_max(
                        pos2(resp.rect.min.x + 1.0, resp.rect.max.y - 2.0),
                        pos2(resp.rect.max.x - 1.0, resp.rect.max.y),
                    );
                    ui.painter().rect_filled(bar, Rounding::ZERO, STATUS_WARN);
                }
                if resp.clicked() && !active {
                    wb.workspace_mode = mode;
                }
            }
        });
    });
}

fn draw_amber_export_cta(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    actions: &mut Vec<StudioAction>,
) {
    let can_direct_export = wb.loaded_scene.is_some() && !wb.is_busy;
    let btn = egui::Button::new(
        RichText::new(wb.tr(TrKey::UiHeaderExportVpk))
            .size(FONT_SIZE_SMALL)
            .strong()
            .color(if can_direct_export {
                AMBER_BTN_TEXT
            } else {
                TEXT_PRIMARY
            }),
    )
    .fill(if can_direct_export {
        STATUS_WARN
    } else {
        Color32::from_rgb(0x5A, 0x43, 0x1E)
    })
    .stroke(Stroke::new(1.0_f32, STATUS_WARN))
    .rounding(Rounding::same(STUDIO_ROUNDING))
    .min_size(Vec2::new(0.0, 26.0));

    if ui.add(btn).clicked() {
        if can_direct_export {
            actions.push(StudioAction::ExportSingleVpkDialog);
        } else {
            wb.workspace_mode = WorkspaceMode::Export;
        }
    }
}

fn draw_updater_control(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    actions: &mut Vec<StudioAction>,
) {
    let status = wb.updater.status().clone();
    let (label, accent, can_apply) = match status.state {
        UpdaterUiState::ReadyToRestart => (
            wb.tr(TrKey::UiHeaderUpdateNow).to_owned(),
            STATUS_OK,
            true,
        ),
        UpdaterUiState::Checking
        | UpdaterUiState::Downloading
        | UpdaterUiState::VerifyingSha256 => (
            status.localized_label(wb.resolved_language),
            STATUS_WARN,
            false,
        ),
        UpdaterUiState::Failed => (
            status.localized_label(wb.resolved_language),
            STATUS_WARN,
            false,
        ),
        UpdaterUiState::Idle | UpdaterUiState::UpToDate => (
            wb.tr(TrKey::UiHeaderCheckUpdates).to_owned(),
            TEXT_SECONDARY,
            false,
        ),
    };

    let btn = egui::Button::new(
        RichText::new(compact_label(&label, 18))
            .size(FONT_SIZE_SMALL)
            .color(if can_apply { STATUS_OK } else { accent }),
    )
    .fill(CARD_FILL)
    .stroke(Stroke::new(
        1.0_f32,
        if can_apply { STATUS_OK } else { STROKE_HAIRLINE },
    ))
    .rounding(Rounding::same(STUDIO_ROUNDING))
    .min_size(Vec2::new(0.0, 26.0));

    if ui.add(btn).clicked() {
        if can_apply {
            actions.push(StudioAction::ApplyStagedUpdate);
        } else {
            wb.updater.check_for_updates_async(true);
        }
    }
}

fn draw_language_selector(ui: &mut Ui, wb: &mut WorkbenchState) {
    // CRITICAL: When closed in `En` mode, display pure ASCII `"English"` (or `"Auto (System)"`
    // when `Auto` resolves to `En`) so zero CJK codepoints appear on the default English screen.
    let closed_label = closed_language_label(wb.ui_language, wb.tr(TrKey::ToolbarLanguageAuto));

    let mut chosen = wb.ui_language;
    ComboBox::from_id_salt("manikin_header_language_combo")
        .width(96.0)
        .selected_text(closed_label)
        .show_ui(ui, |ui| {
            let auto_label = wb.tr(TrKey::ToolbarLanguageAuto);
            ui.selectable_value(&mut chosen, UiLanguage::Auto, auto_label);
            ui.selectable_value(&mut chosen, UiLanguage::En, "English");
            ui.selectable_value(&mut chosen, UiLanguage::ZhCn, "简体中文");
            ui.selectable_value(&mut chosen, UiLanguage::ZhTw, "繁體中文");
            ui.selectable_value(&mut chosen, UiLanguage::Ja, "日本語");
        });

    if chosen != wb.ui_language {
        wb.set_ui_language(chosen);
    }
}

/// Returns the label shown inside the closed Language ComboBox.
pub fn closed_language_label(lang: UiLanguage, auto_label: &str) -> &str {
    match lang {
        UiLanguage::Auto => auto_label,
        UiLanguage::En => "English",
        UiLanguage::ZhCn => "简体中文",
        UiLanguage::ZhTw => "繁體中文",
        UiLanguage::Ja => "日本語",
    }
}

fn compact_label(input: &str, max_chars: usize) -> String {
    let mut chars = input.chars();
    let collected: String = chars.by_ref().take(max_chars).collect();
    if chars.next().is_some() {
        format!("{collected}...")
    } else {
        collected
    }
}
