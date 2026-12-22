//! Shared right-workspace studio cards (`Body & Height` for Mode 1 Assembly and
//! `Addon Metadata` for Mode 5 Export).

use egui::{Frame, Margin, RichText, Rounding, Slider, Stroke, TextEdit, Ui, Vec2};
use manikin_core::models::RetargetOptions;
use manikin_i18n::{tr, TrKey};

use crate::state::WorkbenchState;
use crate::ui::theme::{
    draw_section_header, studio_card_frame, ACCENT_CRIMSON, FONT_SIZE_SMALL, SECONDARY_BTN_FILL,
    SECONDARY_BTN_STROKE, SELECTION_FILL, STUDIO_ROUNDING, TEXT_PRIMARY, TEXT_SECONDARY,
};

fn inspector_card_frame() -> Frame {
    studio_card_frame().inner_margin(Margin::symmetric(8.0, 6.0))
}

fn card_heading(ui: &mut Ui, title: &str) {
    draw_section_header(ui, title);
}

/// Mutually exclusive 3-way height mode mapped onto `RetargetOptions` fields without breaking
/// persisted `WorkspaceProfile` compatibility or existing defaults.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum HeightModeChoice {
    MatchTarget,
    UniformMedian646,
    KeepOriginal,
}

impl HeightModeChoice {
    pub(crate) fn from_options(options: &RetargetOptions) -> Self {
        if !options.match_reference_height {
            Self::KeepOriginal
        } else if options.uniform_median_survivor_height {
            Self::UniformMedian646
        } else {
            Self::MatchTarget
        }
    }

    pub(crate) fn apply_to_workbench(self, wb: &mut WorkbenchState) {
        match self {
            Self::MatchTarget => {
                wb.options.match_reference_height = true;
                wb.set_uniform_median_survivor_height(false);
            }
            Self::UniformMedian646 => {
                wb.options.match_reference_height = true;
                wb.set_uniform_median_survivor_height(true);
            }
            Self::KeepOriginal => {
                wb.options.match_reference_height = false;
                wb.set_uniform_median_survivor_height(false);
            }
        }
    }
}

pub(crate) fn draw_retarget_scale_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    let lang = wb.resolved_language;
    inspector_card_frame().show(ui, |ui| {
        let card_w = ui.available_width();
        ui.set_width(card_w);
        ui.set_max_width(card_w);
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);
        ui.spacing_mut().interact_size.y = 18.0;
        ui.spacing_mut().slider_width = 140.0;
        card_heading(ui, tr(lang, TrKey::PanelRetargetAndHeight));

        let current_mode = HeightModeChoice::from_options(&wb.options);

        // Active target survivor readout
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::LabelTargetSurvivor))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            );
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                let target_text = if current_mode == HeightModeChoice::KeepOriginal {
                    wb.active_survivor.display_name().to_owned()
                } else {
                    format!(
                        "{} ({:.1}\")",
                        wb.active_survivor.display_name(),
                        wb.effective_target_head_height_inches()
                    )
                };
                ui.label(
                    RichText::new(target_text)
                        .size(FONT_SIZE_SMALL)
                        .strong()
                        .color(TEXT_PRIMARY),
                );
            });
        });

        let mut changed_geometry = false;

        // Mutually exclusive 3-way height mode segmented control
        let seg_gap = 4.0;
        let seg_w = ((ui.available_width() - seg_gap * 2.0) / 3.0).max(60.0);
        let mut next_mode = current_mode;

        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = seg_gap;
            for (choice, label_key, tip_key) in [
                (
                    HeightModeChoice::MatchTarget,
                    TrKey::UiHeightModeMatchSurvivor,
                    TrKey::UiTipHeightMatchTarget,
                ),
                (
                    HeightModeChoice::UniformMedian646,
                    TrKey::UiHeightModeUniformMedian,
                    TrKey::UiTipHeightUniformMedian,
                ),
                (
                    HeightModeChoice::KeepOriginal,
                    TrKey::UiHeightModeCustomScale,
                    TrKey::UiTipHeightKeepOriginal,
                ),
            ] {
                let selected = current_mode == choice;
                let btn = egui::Button::new(
                    RichText::new(tr(lang, label_key))
                        .size(11.0)
                        .strong()
                        .color(if selected {
                            TEXT_PRIMARY
                        } else {
                            TEXT_SECONDARY
                        }),
                )
                .fill(if selected {
                    SELECTION_FILL
                } else {
                    SECONDARY_BTN_FILL
                })
                .stroke(Stroke::new(
                    1.0_f32,
                    if selected {
                        ACCENT_CRIMSON
                    } else {
                        SECONDARY_BTN_STROKE
                    },
                ))
                .rounding(Rounding::same(STUDIO_ROUNDING))
                .min_size(Vec2::new(seg_w, 24.0));

                if ui.add(btn).on_hover_text(tr(lang, tip_key)).clicked() && !selected {
                    next_mode = choice;
                }
            }
        });

        if next_mode != current_mode {
            next_mode.apply_to_workbench(wb);
            changed_geometry = true;
        }

        // Body scale slider directly below the 3-way height selector
        let scale_tip = tr(lang, TrKey::UiTipHeightScale);
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::OptHeightScale))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            )
            .on_hover_text(scale_tip);
            if ui
                .add(
                    Slider::new(&mut wb.options.height_scale, 0.5..=1.5)
                        .step_by(0.01)
                        .fixed_decimals(2),
                )
                .on_hover_text(scale_tip)
                .changed()
            {
                changed_geometry = true;
            }
        });

        if changed_geometry {
            wb.viewport.state.geometry_revision =
                wb.viewport.state.geometry_revision.wrapping_add(1);
            wb.viewport.mark_pose_dirty();
            wb.sync_roster_matrix();
        }
    });
}

pub(crate) fn draw_addon_metadata_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    inspector_card_frame().show(ui, |ui| {
        let card_w = ui.available_width();
        ui.set_width(card_w);
        ui.set_max_width(card_w);
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 4.0);
        card_heading(ui, wb.tr(TrKey::UiSectionAddonMetadata));

        ui.label(
            RichText::new(wb.tr(TrKey::LabelAddonTitle))
                .size(FONT_SIZE_SMALL)
                .color(TEXT_SECONDARY),
        );
        ui.add(TextEdit::singleline(&mut wb.options.addon_title).desired_width(f32::INFINITY));

        ui.label(
            RichText::new(wb.tr(TrKey::LabelAddonAuthor))
                .size(FONT_SIZE_SMALL)
                .color(TEXT_SECONDARY),
        );
        ui.add(TextEdit::singleline(&mut wb.options.addon_author).desired_width(f32::INFINITY));

        ui.label(
            RichText::new(wb.tr(TrKey::LabelAddonDescription))
                .size(FONT_SIZE_SMALL)
                .color(TEXT_SECONDARY),
        );
        ui.add(
            TextEdit::multiline(&mut wb.options.addon_description)
                .desired_rows(2)
                .desired_width(f32::INFINITY),
        );
    });
}

#[cfg(test)]
mod tests {
    use super::HeightModeChoice;
    use manikin_core::models::RetargetOptions;

    #[test]
    fn height_mode_choice_maps_retarget_options_without_breaking_defaults() {
        let mut opts = RetargetOptions::default();
        assert_eq!(HeightModeChoice::from_options(&opts), HeightModeChoice::MatchTarget);

        opts.match_reference_height = true;
        opts.uniform_median_survivor_height = true;
        assert_eq!(
            HeightModeChoice::from_options(&opts),
            HeightModeChoice::UniformMedian646
        );

        opts.match_reference_height = false;
        opts.uniform_median_survivor_height = false;
        assert_eq!(
            HeightModeChoice::from_options(&opts),
            HeightModeChoice::KeepOriginal
        );
    }
}
