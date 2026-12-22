//! Right full-height independent scrollable inspector workspace (Plan A).
//!
//! Switches cleanly with `WorkbenchState::workspace_mode`:
//! - Mode 1 (`Assembly`): 3-layer IA:
//!   - Layer 1 (Core Appearance, expanded): Card 1 Body & Height (3-way segmented height mode +
//!     body scale), Card 2 Style & Materials (Lightwarp, Outline + thickness, `$alphatest`,
//!     Self-lit boost), Card 3 Physics & First-Person (`$JiggleBone` + swing range, `v_arms`,
//!     plus default-collapsed per-chain stiffness/damping/toggles).
//!   - Layer 2 (Outfits & Parts): Card 4 compact searchable part table (`Show` / `Hide` /
//!     `In-game toggle (L4N)` + per-part `1P` toggle).
//!   - Layer 3 (Troubleshooting, default-collapsed): Section 5 Advanced Skeleton Tuning
//!     (`$proportiontrick`, ground offset, arm fold, weapon hand offset).
//! - Mode 2 (`Preview3D`): `1P FOV` (`51°–75°`) + 3P camera presets (persona switching lives
//!   exclusively in the viewport top-left chips); 8 scenario filter chips; 1,000+ L4D2 animation
//!   catalog + blend sliders; official + third-party weapon catalog; lighting & debug overlays.
//! - Modes 3 (`Portrait`), 4 (`Voice`), 5 (`Export`): Full-height dedicated workspaces:
//!   - Mode 3 (`Portrait`): `Generate in-game portraits (VGUI)` toggle, 2×2 4-slot live VGUI
//!     preview, 3D bust capture & framing sliders, backdrop swatches + custom RGB picker.
//!   - Mode 4 (`Voice`): Tri-state selector (`Original` / `8 Preset Cards` / `Local Folder`).
//!   - Mode 5 (`Export`): Mod metadata, Export & Install CTAs + auto-install toggle + relocated
//!     Model Compiler selector, Environment Doctor, Pre-Flight & Conflict Scanner, Build Log.

use egui::{
    Color32, ComboBox, DragValue, Frame, Margin, ProgressBar, RichText, Rounding, ScrollArea,
    Sense, Slider, Stroke, TextEdit, Ui, Vec2,
};
use manikin_core::diagnostics::{AvatarDiagnosticSeverity, DoctorStatus};
use manikin_core::models::{
    CompilerKind, PartExportMode, PortraitBackgroundPreset, PortraitSourceMode, VoicePresetId,
};
use manikin_core::retarget::inspect_physbone_chains;
use manikin_core::source_engine::{SourceAnimationCategory, WeaponCategory, WeaponSource};
use manikin_i18n::{tr, tr_fmt, TrKey};

use crate::state::{
    portrait_bg_label, portrait_framing_label, CustomVoiceScanState, ScenarioFilter, ViewPersona,
    VoiceAuditionStatus, VoiceSelectionMode, WorkbenchState, WorkspaceMode, PORTRAIT_BG_PRESETS,
    PORTRAIT_FRAMING_PRESETS,
};
use crate::ui::app::{StudioAction, StudioRenderTextures};
use crate::ui::inspector::{draw_addon_metadata_card, draw_retarget_scale_card};
use crate::ui::theme::{
    add_primary_cta_button, draw_section_header, paint_film_grain_overlay, secondary_button,
    studio_card_frame, ACCENT_CRIMSON, ACCENT_CRIMSON_SOFT_BORDER, CARD_FILL, EXTREME_BG,
    FONT_SIZE_SMALL, NOTICE_CARD_BORDER, NOTICE_CARD_FILL, PANEL_FILL, PRIMARY_BTN_FILL,
    PRIMARY_BTN_TEXT, SECONDARY_BTN_FILL, SECONDARY_BTN_STROKE, SELECTION_FILL, STATUS_ERROR,
    STATUS_OK, STATUS_WARN, STROKE_HAIRLINE, STUDIO_ROUNDING, TEXT_BODY_WARM, TEXT_MUTED,
    TEXT_PRIMARY, TEXT_SECONDARY,
};
use crate::wgpu_viewport::{CameraPreset, PreviewLightingMode};

/// Default width of the full-height right workspace panel in logical points.
pub const RIGHT_PANEL_DEFAULT_WIDTH: f32 = 384.0;

/// Minimum resizable width of the right workspace panel in logical points.
pub const RIGHT_PANEL_MIN_WIDTH: f32 = 320.0;

/// Maximum resizable width of the right workspace panel in logical points.
pub const RIGHT_PANEL_MAX_WIDTH: f32 = 460.0;

/// Transient UI state owned by the right workspace panel (search filters, etc.).
#[derive(Debug, Clone, Default)]
pub struct RightPanelUiState {
    pub part_search_query: String,
    pub weapon_search_query: String,
}

/// Renders the right full-height independent scrollable workspace (`SidePanel::right`).
pub fn show_right_panel(
    ctx: &egui::Context,
    wb: &mut WorkbenchState,
    textures: &StudioRenderTextures,
    ui_state: &mut RightPanelUiState,
    actions: &mut Vec<StudioAction>,
) {
    let panel_frame = Frame {
        fill: PANEL_FILL,
        stroke: Stroke::new(1.0_f32, STROKE_HAIRLINE),
        inner_margin: Margin::symmetric(10.0, 8.0),
        outer_margin: Margin::ZERO,
        rounding: Rounding::ZERO,
        shadow: egui::epaint::Shadow::NONE,
    };

    egui::SidePanel::right("manikin_right_workspace")
        .default_width(RIGHT_PANEL_DEFAULT_WIDTH)
        .width_range(RIGHT_PANEL_MIN_WIDTH..=RIGHT_PANEL_MAX_WIDTH)
        .resizable(true)
        .frame(panel_frame)
        .show(ctx, |ui| {
            let panel_rect = ui.max_rect().expand2(Vec2::new(10.0, 8.0));
            paint_film_grain_overlay(ui.painter(), panel_rect, textures.film_grain, 1.0);

            ScrollArea::vertical()
                .id_salt(("manikin_right_workspace_scroll", wb.workspace_mode as u8))
                .auto_shrink([false, false])
                .scroll_bar_visibility(egui::scroll_area::ScrollBarVisibility::VisibleWhenNeeded)
                .show(ui, |ui| {
                    let w = ui.available_width();
                    ui.set_max_width(w);
                    ui.spacing_mut().item_spacing = Vec2::new(6.0, 7.0);

                    match wb.workspace_mode {
                        WorkspaceMode::Assembly => {
                            draw_assembly_workspace(ui, wb, ui_state);
                        }
                        WorkspaceMode::Preview3D => {
                            draw_preview3d_workspace(ui, wb, ui_state, actions);
                        }
                        WorkspaceMode::Portrait => {
                            draw_portrait_workspace(ui, wb, textures, actions);
                        }
                        WorkspaceMode::Voice => {
                            draw_voice_workspace(ui, wb, actions);
                        }
                        WorkspaceMode::Export => {
                            draw_export_workspace(ui, wb, actions);
                        }
                    }
                });
        });
}

fn card_frame() -> Frame {
    studio_card_frame().inner_margin(Margin::symmetric(8.0, 6.0))
}

// ============================================================================
// Mode 1: Assembly Workspace (3-Layer Information Architecture)
// ============================================================================

fn draw_assembly_workspace(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    ui_state: &mut RightPanelUiState,
) {
    // Layer 1: Core Appearance (first screen, expanded by default)
    draw_retarget_scale_card(ui, wb);
    draw_assembly_style_materials_card(ui, wb);
    draw_assembly_physics_fp_card(ui, wb);

    // Layer 2: Outfits & In-Game Switching (middle section, compact)
    draw_assembly_parts_card(ui, wb, ui_state);

    // Layer 3: Troubleshooting & Advanced Skeleton Tuning (bottom, collapsed by default)
    draw_assembly_skeleton_advanced_card(ui, wb);
}

fn draw_assembly_style_materials_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    let lang = wb.resolved_language;
    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 4.0);
        ui.spacing_mut().slider_width = 135.0;

        draw_section_header(ui, tr(lang, TrKey::UiAssemblyStyleMaterialsTitle));

        let mut changed_material = false;

        if ui
            .checkbox(
                &mut wb.options.enable_anime_lightwarp,
                tr(lang, TrKey::OptEnableAnimeLightwarp),
            )
            .on_hover_text(tr(lang, TrKey::UiTipAnimeLightwarp))
            .changed()
        {
            wb.viewport.state.enable_anime_lightwarp = wb.options.enable_anime_lightwarp;
            changed_material = true;
        }

        if ui
            .checkbox(
                &mut wb.options.enable_outline,
                tr(lang, TrKey::OptEnableOutline),
            )
            .on_hover_text(tr(lang, TrKey::UiTipOutline))
            .changed()
        {
            wb.viewport.state.show_outline = wb.options.enable_outline;
            changed_material = true;
        }

        if wb.options.enable_outline {
            let tip = tr(lang, TrKey::UiTipOutlineWidth);
            ui.horizontal(|ui| {
                ui.add_space(16.0);
                ui.label(
                    RichText::new(tr(lang, TrKey::UiLabelOutlineWidth))
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_SECONDARY),
                )
                .on_hover_text(tip);
                if ui
                    .add(
                        Slider::new(&mut wb.options.outline_width_inches, 0.02..=0.50)
                            .step_by(0.01)
                            .fixed_decimals(2),
                    )
                    .on_hover_text(tip)
                    .changed()
                {
                    changed_material = true;
                }
            });
        }

        if ui
            .checkbox(
                &mut wb.options.enable_alpha_test_cutout,
                tr(lang, TrKey::OptEnableAlphaTestCutout),
            )
            .on_hover_text(tr(lang, TrKey::UiTipAlphaTestCutout))
            .changed()
        {
            wb.viewport.state.enable_alpha_test_cutout = wb.options.enable_alpha_test_cutout;
            changed_material = true;
        }

        if ui
            .checkbox(
                &mut wb.options.unlit_self_illum,
                tr(lang, TrKey::UiAssemblyUnlitSelfIllum),
            )
            .on_hover_text(tr(lang, TrKey::UiTipUnlitSelfIllum))
            .changed()
        {
            wb.viewport.state.unlit_self_illum = wb.options.unlit_self_illum;
            changed_material = true;
        }

        if changed_material {
            wb.viewport.state.material_revision =
                wb.viewport.state.material_revision.wrapping_add(1);
            wb.sync_roster_matrix();
        }
    });
}

fn draw_assembly_physics_fp_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    let lang = wb.resolved_language;
    let chains = wb
        .loaded_scene
        .as_ref()
        .map(inspect_physbone_chains)
        .unwrap_or_default();

    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 4.0);
        ui.spacing_mut().slider_width = 135.0;

        draw_section_header(ui, tr(lang, TrKey::UiAssemblyPhysicsFpTitle));

        let mut changed_geometry = false;
        let mut reset_jiggle = false;

        if ui
            .checkbox(
                &mut wb.options.enable_jiggle_bones,
                tr(lang, TrKey::OptEnableJiggleBones),
            )
            .on_hover_text(tr(lang, TrKey::UiTipJiggleBones))
            .changed()
        {
            wb.viewport.state.enable_jiggle_bones = wb.options.enable_jiggle_bones;
            changed_geometry = true;
            reset_jiggle = true;
        }

        if wb.options.enable_jiggle_bones {
            let cone_tip = tr(lang, TrKey::UiTipJiggleConeAngle);
            ui.horizontal(|ui| {
                ui.add_space(16.0);
                ui.label(
                    RichText::new(tr(lang, TrKey::OptJiggleConeAngle))
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_SECONDARY),
                )
                .on_hover_text(cone_tip);
                if ui
                    .add(
                        Slider::new(&mut wb.options.jiggle_cone_angle_deg, 5.0..=60.0)
                            .step_by(1.0)
                            .fixed_decimals(0)
                            .suffix("°"),
                    )
                    .on_hover_text(cone_tip)
                    .changed()
                {
                    wb.viewport.state.jiggle_cone_angle_deg = wb.options.jiggle_cone_angle_deg;
                    wb.sync_roster_matrix();
                }
            });
        }

        if ui
            .checkbox(
                &mut wb.options.generate_first_person_arms,
                tr(lang, TrKey::UiOptExport1pVArms),
            )
            .on_hover_text(tr(lang, TrKey::UiTipExport1pArms))
            .changed()
        {
            wb.viewport.state.generate_first_person_arms = wb.options.generate_first_person_arms;
            changed_geometry = true;
        }

        // Default-collapsed per-chain PhysBone fine-tuning drawer
        let count_str = chains.len().to_string();
        let adv_title = tr_fmt(
            lang,
            TrKey::UiAssemblyPhysAdvancedFmt,
            &[("count", &count_str)],
        );
        let collapse_resp = egui::CollapsingHeader::new(
            RichText::new(adv_title)
                .size(FONT_SIZE_SMALL)
                .color(TEXT_SECONDARY),
        )
        .id_salt("manikin_assembly_physbone_advanced")
        .default_open(false)
        .show(ui, |ui| {
            ui.spacing_mut().item_spacing = Vec2::new(6.0, 4.0);
            ui.spacing_mut().slider_width = 130.0;

            let stiff_tip = tr(lang, TrKey::UiTipPhysStiffness);
            ui.horizontal(|ui| {
                ui.label(
                    RichText::new(tr(lang, TrKey::UiAssemblyPhysStiffness))
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_SECONDARY),
                )
                .on_hover_text(stiff_tip);
                if ui
                    .add(
                        Slider::new(&mut wb.options.jiggle_stiffness, 0.0..=1.0)
                            .step_by(0.02)
                            .fixed_decimals(2),
                    )
                    .on_hover_text(stiff_tip)
                    .changed()
                {
                    changed_geometry = true;
                    reset_jiggle = true;
                }
            });

            let damp_tip = tr(lang, TrKey::UiTipPhysDamping);
            ui.horizontal(|ui| {
                ui.label(
                    RichText::new(tr(lang, TrKey::UiAssemblyPhysDamping))
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_SECONDARY),
                )
                .on_hover_text(damp_tip);
                if ui
                    .add(
                        Slider::new(&mut wb.options.jiggle_damping, 0.0..=1.0)
                            .step_by(0.02)
                            .fixed_decimals(2),
                    )
                    .on_hover_text(damp_tip)
                    .changed()
                {
                    changed_geometry = true;
                    reset_jiggle = true;
                }
            });

            if chains.is_empty() {
                ui.label(
                    RichText::new(tr(lang, TrKey::UiAssemblyPhysEmpty))
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_MUTED),
                );
            } else {
                ui.columns(3, |cols| {
                    cols[0].spacing_mut().button_padding = Vec2::new(4.0, 2.0);
                    cols[1].spacing_mut().button_padding = Vec2::new(4.0, 2.0);
                    cols[2].spacing_mut().button_padding = Vec2::new(4.0, 2.0);

                    if cols[0]
                        .add_sized(
                            [cols[0].available_width(), 22.0],
                            secondary_button(tr(lang, TrKey::UiAssemblyPhysAllOn)),
                        )
                        .clicked()
                    {
                        for c in &chains {
                            wb.options
                                .phys_bone_chain_overrides
                                .insert(c.root_bone_name.clone(), true);
                        }
                        changed_geometry = true;
                        reset_jiggle = true;
                    }
                    if cols[1]
                        .add_sized(
                            [cols[1].available_width(), 22.0],
                            secondary_button(tr(lang, TrKey::UiAssemblyPhysReset)),
                        )
                        .clicked()
                    {
                        wb.options.phys_bone_chain_overrides.clear();
                        changed_geometry = true;
                        reset_jiggle = true;
                    }
                    if cols[2]
                        .add_sized(
                            [cols[2].available_width(), 22.0],
                            secondary_button(tr(lang, TrKey::UiAssemblyPhysAllOff)),
                        )
                        .clicked()
                    {
                        for c in &chains {
                            wb.options
                                .phys_bone_chain_overrides
                                .insert(c.root_bone_name.clone(), false);
                        }
                        changed_geometry = true;
                        reset_jiggle = true;
                    }
                });

                ScrollArea::vertical()
                    .id_salt("manikin_assembly_physbone_scroll")
                    .max_height(135.0)
                    .auto_shrink([false, true])
                    .show(ui, |ui| {
                        ui.spacing_mut().item_spacing.y = 2.0;
                        for chain in &chains {
                            let mut enabled = wb
                                .options
                                .phys_bone_chain_overrides
                                .get(&chain.root_bone_name)
                                .copied()
                                .unwrap_or(chain.default_enabled);
                            let label = format!("{} ({})", chain.display_name, chain.bone_count);
                            if ui.checkbox(&mut enabled, label).changed() {
                                wb.options
                                    .phys_bone_chain_overrides
                                    .insert(chain.root_bone_name.clone(), enabled);
                                changed_geometry = true;
                                reset_jiggle = true;
                            }
                        }
                    });
            }
        });
        collapse_resp
            .header_response
            .on_hover_text(tr(lang, TrKey::UiTipPhysAdvanced));

        if reset_jiggle {
            wb.viewport.reset_jiggle_physics();
        }
        if changed_geometry {
            wb.viewport.state.geometry_revision =
                wb.viewport.state.geometry_revision.wrapping_add(1);
            wb.sync_roster_matrix();
        }
    });
}

fn draw_assembly_parts_card(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    ui_state: &mut RightPanelUiState,
) {
    let part_summaries: Vec<(String, usize, bool)> = wb
        .loaded_scene
        .as_ref()
        .map(|scene| {
            scene
                .mesh_parts
                .iter()
                .map(|p| (p.name.clone(), p.vertices.len() / 3, p.default_active))
                .collect()
        })
        .unwrap_or_default();

    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        let title = format!(
            "{} ({})",
            wb.tr(TrKey::UiAssemblyPartsTitle),
            part_summaries.len()
        );
        draw_section_header(ui, &title);

        if part_summaries.is_empty() {
            ui.label(
                RichText::new(wb.tr(TrKey::LabelNoAvatarLoaded))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_MUTED),
            );
            return;
        }

        // Search box + Show All button
        let mut show_all_clicked = false;
        ui.horizontal(|ui| {
            let btn_w = 82.0;
            let search_w = (ui.available_width() - btn_w - 6.0).max(120.0);
            ui.add(
                TextEdit::singleline(&mut ui_state.part_search_query)
                    .hint_text(wb.tr(TrKey::UiAssemblySearchPlaceholder))
                    .desired_width(search_w),
            );
            if ui
                .add_sized(
                    [btn_w, 22.0],
                    secondary_button(wb.tr(TrKey::UiAssemblyShowAll)),
                )
                .clicked()
            {
                show_all_clicked = true;
            }
        });

        let mut any_changed = false;
        if show_all_clicked {
            for (part_name, _, _) in &part_summaries {
                wb.options
                    .part_modes
                    .insert(part_name.clone(), PartExportMode::AlwaysVisible);
                wb.viewport
                    .set_part_visibility(part_name.clone(), PartExportMode::AlwaysVisible);
            }
            any_changed = true;
        }

        let lang = wb.resolved_language;
        let needle = ui_state.part_search_query.trim().to_ascii_lowercase();
        let mode_vis_label = tr(lang, TrKey::UiAssemblyModeVisible);
        let mode_hid_label = tr(lang, TrKey::UiAssemblyModeHidden);
        let mode_l4n_label = tr(lang, TrKey::UiAssemblyModeL4n);
        let l4n_group_label = tr(lang, TrKey::UiAssemblyL4nGroup);
        let l4n_opt_label = tr(lang, TrKey::UiAssemblyL4nOption);
        let l4n_blank_label = tr(lang, TrKey::UiAssemblyL4nBlank);
        let badge_1p_label = tr(lang, TrKey::UiAssembly1pBadge);
        let tip_1p = tr(lang, TrKey::UiTipPart1pToggle);
        let tip_show = tr(lang, TrKey::UiTipPartShow);
        let tip_hide = tr(lang, TrKey::UiTipPartHide);
        let tip_l4n = tr(lang, TrKey::UiTipPartL4n);

        ScrollArea::vertical()
            .id_salt("manikin_assembly_parts_scroll")
            .max_height(185.0)
            .auto_shrink([false, true])
            .show(ui, |ui| {
                ui.spacing_mut().item_spacing = Vec2::new(4.0, 4.0);

                for (part_name, tri_count, default_active) in &part_summaries {
                    if !needle.is_empty() && !part_name.to_ascii_lowercase().contains(&needle) {
                        continue;
                    }

                    let current_mode = wb
                        .options
                        .part_modes
                        .get(part_name)
                        .copied()
                        .unwrap_or(if *default_active {
                            PartExportMode::AlwaysVisible
                        } else {
                            PartExportMode::Hidden
                        });

                    let mut next_mode = current_mode;
                    let mut show_in_1p = wb
                        .options
                        .first_person_arm_part_overrides
                        .get(part_name)
                        .copied()
                        .unwrap_or(true);

                    Frame::none()
                        .fill(EXTREME_BG)
                        .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
                        .rounding(Rounding::same(STUDIO_ROUNDING))
                        .inner_margin(Margin::symmetric(6.0, 4.0))
                        .show(ui, |ui| {
                            ui.set_width(ui.available_width());
                            ui.spacing_mut().item_spacing = Vec2::new(4.0, 3.0);

                            // Top row: part name + triangle count + independent 1P toggle
                            ui.horizontal(|ui| {
                                ui.add(
                                    egui::Label::new(
                                        RichText::new(part_name)
                                            .size(FONT_SIZE_SMALL)
                                            .strong()
                                            .color(if current_mode == PartExportMode::Hidden {
                                                TEXT_MUTED
                                            } else {
                                                TEXT_PRIMARY
                                            }),
                                    )
                                    .truncate(),
                                );

                                ui.with_layout(
                                    egui::Layout::right_to_left(egui::Align::Center),
                                    |ui| {
                                        let toggle_1p = egui::Button::new(
                                            RichText::new(badge_1p_label)
                                                .size(10.0)
                                                .strong()
                                                .color(if show_in_1p {
                                                    PRIMARY_BTN_TEXT
                                                } else {
                                                    TEXT_MUTED
                                                }),
                                        )
                                        .fill(if show_in_1p {
                                            SELECTION_FILL
                                        } else {
                                            CARD_FILL
                                        })
                                        .stroke(Stroke::new(
                                            1.0_f32,
                                            if show_in_1p {
                                                STATUS_OK
                                            } else {
                                                STROKE_HAIRLINE
                                            },
                                        ))
                                        .rounding(Rounding::same(STUDIO_ROUNDING))
                                        .min_size(Vec2::new(28.0, 18.0));

                                        if ui.add(toggle_1p).on_hover_text(tip_1p).clicked() {
                                            show_in_1p = !show_in_1p;
                                            wb.options
                                                .first_person_arm_part_overrides
                                                .insert(part_name.clone(), show_in_1p);
                                            any_changed = true;
                                        }

                                        ui.label(
                                            RichText::new(format!("{tri_count} △"))
                                                .size(10.0)
                                                .color(TEXT_MUTED),
                                        );
                                    },
                                );
                            });

                            // Second row: 3-state mode segmented buttons
                            ui.horizontal(|ui| {
                                ui.spacing_mut().item_spacing.x = 3.0;
                                for (mode, label, active_stroke, tip) in [
                                    (
                                        PartExportMode::AlwaysVisible,
                                        mode_vis_label,
                                        STATUS_OK,
                                        tip_show,
                                    ),
                                    (PartExportMode::Hidden, mode_hid_label, TEXT_MUTED, tip_hide),
                                    (
                                        PartExportMode::BodygroupToggle,
                                        mode_l4n_label,
                                        STATUS_WARN,
                                        tip_l4n,
                                    ),
                                ] {
                                    let active = current_mode == mode;
                                    let btn = egui::Button::new(
                                        RichText::new(label)
                                            .size(10.5)
                                            .color(if active {
                                                TEXT_PRIMARY
                                            } else {
                                                TEXT_SECONDARY
                                            }),
                                    )
                                    .fill(if active { SELECTION_FILL } else { CARD_FILL })
                                    .stroke(Stroke::new(
                                        1.0_f32,
                                        if active {
                                            active_stroke
                                        } else {
                                            STROKE_HAIRLINE
                                        },
                                    ))
                                    .rounding(Rounding::same(STUDIO_ROUNDING))
                                    .min_size(Vec2::new(0.0, 20.0));

                                    if ui.add(btn).on_hover_text(tip).clicked() {
                                        next_mode = mode;
                                    }
                                }
                            });

                            if next_mode != current_mode {
                                wb.options.part_modes.insert(part_name.clone(), next_mode);
                                wb.viewport.set_part_visibility(part_name.clone(), next_mode);
                                any_changed = true;
                            }

                            // Inline L4N Bodygroup controls when BodygroupToggle is active
                            if next_mode == PartExportMode::BodygroupToggle {
                                let group_entry = wb
                                    .options
                                    .part_bodygroup_groups
                                    .entry(part_name.clone())
                                    .or_insert_with(|| part_name.clone());
                                let group_key = if group_entry.trim().is_empty() {
                                    part_name.clone()
                                } else {
                                    group_entry.trim().to_owned()
                                };

                                ui.horizontal(|ui| {
                                    ui.label(
                                        RichText::new(l4n_group_label)
                                            .size(10.5)
                                            .color(TEXT_SECONDARY),
                                    );
                                    if ui
                                        .add(
                                            TextEdit::singleline(group_entry)
                                                .desired_width(105.0),
                                        )
                                        .changed()
                                    {
                                        any_changed = true;
                                    }

                                    ui.label(
                                        RichText::new(l4n_opt_label)
                                            .size(10.5)
                                            .color(TEXT_SECONDARY),
                                    );
                                    let opt_idx = wb
                                        .options
                                        .part_bodygroup_options
                                        .entry(part_name.clone())
                                        .or_insert(1);
                                    if ui
                                        .add(
                                            DragValue::new(opt_idx)
                                                .range(1..=8)
                                                .speed(0.1),
                                        )
                                        .changed()
                                    {
                                        any_changed = true;
                                    }

                                    let blank_flag = wb
                                        .options
                                        .bodygroup_include_blank_overrides
                                        .entry(group_key)
                                        .or_insert(true);
                                    if ui.checkbox(blank_flag, l4n_blank_label).changed() {
                                        any_changed = true;
                                    }
                                });
                            }
                        });
                }
            });

        if any_changed {
            wb.viewport.state.geometry_revision =
                wb.viewport.state.geometry_revision.wrapping_add(1);
            wb.viewport.state.part_geometry_revision =
                wb.viewport.state.part_geometry_revision.wrapping_add(1);
            wb.viewport.mark_pose_dirty();
            wb.sync_roster_matrix();
        }
    });
}

fn draw_assembly_skeleton_advanced_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    let lang = wb.resolved_language;
    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 4.0);
        ui.spacing_mut().slider_width = 135.0;

        let mut changed = false;

        egui::CollapsingHeader::new(
            RichText::new(tr(lang, TrKey::UiAssemblyRetargetTuning))
                .size(FONT_SIZE_SMALL)
                .strong()
                .color(TEXT_SECONDARY),
        )
        .id_salt("manikin_assembly_skeleton_advanced")
        .default_open(false)
        .show(ui, |ui| {
            ui.spacing_mut().item_spacing = Vec2::new(6.0, 4.5);

            if ui
                .checkbox(
                    &mut wb.options.enable_proportion_trick,
                    tr(lang, TrKey::OptEnableProportionTrick),
                )
                .on_hover_text(tr(lang, TrKey::UiTipProportionTrick))
                .changed()
            {
                changed = true;
            }

            let ground_tip = tr(lang, TrKey::UiTipGroundOffset);
            ui.horizontal(|ui| {
                ui.label(
                    RichText::new(tr(lang, TrKey::UiAssemblyGroundOffset))
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_SECONDARY),
                )
                .on_hover_text(ground_tip);
                if ui
                    .add(
                        Slider::new(&mut wb.options.ground_offset_inches, -12.0..=12.0)
                            .step_by(0.1)
                            .fixed_decimals(1)
                            .suffix("\""),
                    )
                    .on_hover_text(ground_tip)
                    .changed()
                {
                    changed = true;
                }
            });

            let fold_tip = tr(lang, TrKey::UiTipArmFold);
            ui.horizontal(|ui| {
                ui.label(
                    RichText::new(tr(lang, TrKey::UiAssemblyArmFold))
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_SECONDARY),
                )
                .on_hover_text(fold_tip);
                if ui
                    .add(
                        Slider::new(&mut wb.options.arm_fold_angle_deg, -30.0..=60.0)
                            .step_by(1.0)
                            .fixed_decimals(0)
                            .suffix("°"),
                    )
                    .on_hover_text(fold_tip)
                    .changed()
                {
                    changed = true;
                }
            });

            let weapon_tip = tr(lang, TrKey::UiTipWeaponOffset);
            ui.label(
                RichText::new(tr(lang, TrKey::UiAssemblyWeaponOffset))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            )
            .on_hover_text(weapon_tip);
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 6.0;
                for (axis_label, val) in [
                    ("X", &mut wb.options.weapon_hand_offset.x),
                    ("Y", &mut wb.options.weapon_hand_offset.y),
                    ("Z", &mut wb.options.weapon_hand_offset.z),
                ] {
                    ui.label(
                        RichText::new(axis_label)
                            .size(FONT_SIZE_SMALL)
                            .color(TEXT_MUTED),
                    );
                    if ui
                        .add(
                            DragValue::new(val)
                                .range(-6.0..=6.0)
                                .speed(0.05)
                                .fixed_decimals(2),
                        )
                        .on_hover_text(weapon_tip)
                        .changed()
                    {
                        changed = true;
                    }
                }
            });
        });

        if changed {
            wb.viewport.state.geometry_revision =
                wb.viewport.state.geometry_revision.wrapping_add(1);
            wb.viewport.mark_pose_dirty();
            wb.sync_roster_matrix();
        }
    });
}

// ============================================================================
// Mode 2: 3D Preview Workspace
// ============================================================================

fn draw_preview3d_workspace(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    ui_state: &mut RightPanelUiState,
    actions: &mut Vec<StudioAction>,
) {
    draw_preview_persona_camera_card(ui, wb);
    draw_preview_scenario_card(ui, wb);
    draw_preview_animation_catalog_card(ui, wb);
    draw_preview_weapon_catalog_card(ui, wb, ui_state, actions);
    draw_preview_lighting_overlays_card(ui, wb);
}

fn draw_preview_persona_camera_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    let lang = wb.resolved_language;
    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        draw_section_header(ui, tr(lang, TrKey::UiPreviewPersonaTitle));

        // 1P Viewmodel FOV slider (51°–75°) — persona switcher lives exclusively on viewport top-left
        let mut fov = wb.preview.viewmodel_fov_deg;
        let fov_tip = tr(lang, TrKey::UiTipPreview1pFov);
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::UiPreview1pFov))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            )
            .on_hover_text(fov_tip);
            ui.spacing_mut().slider_width = 140.0;
            if ui
                .add(
                    Slider::new(&mut fov, 51.0..=75.0)
                        .step_by(1.0)
                        .fixed_decimals(0)
                        .suffix("°"),
                )
                .on_hover_text(fov_tip)
                .changed()
            {
                wb.preview.set_viewmodel_fov(fov);
                wb.viewport.state.viewmodel_fov_deg = wb.preview.viewmodel_fov_deg;
                wb.viewport.mark_pose_dirty();
            }
        });

        // Quick 3P camera presets: FullBody / Head / ThreeQuarter / Back
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = Vec2::new(4.0, 4.0);
            for (preset, key) in [
                (CameraPreset::FullBody, TrKey::UiPreviewCameraFull),
                (CameraPreset::HeadCloseup, TrKey::UiPreviewCameraHead),
                (
                    CameraPreset::ThreeQuarter,
                    TrKey::UiPreviewCameraThreeQuarter,
                ),
                (CameraPreset::Back, TrKey::UiPreviewCameraBack),
            ] {
                let active =
                    !wb.viewport.is_first_person() && wb.viewport.state.active_preset == preset;
                let btn = egui::Button::new(
                    RichText::new(wb.tr(key))
                        .size(FONT_SIZE_SMALL)
                        .color(if active { TEXT_PRIMARY } else { TEXT_SECONDARY }),
                )
                .fill(if active { SELECTION_FILL } else { CARD_FILL })
                .stroke(Stroke::new(
                    1.0_f32,
                    if active { STATUS_WARN } else { STROKE_HAIRLINE },
                ))
                .rounding(Rounding::same(STUDIO_ROUNDING))
                .min_size(Vec2::new(0.0, 22.0));

                if ui.add(btn).clicked() {
                    if wb.preview.persona.is_first_person() {
                        wb.set_view_persona(ViewPersona::ThirdPerson3P);
                    }
                    wb.viewport.set_camera_preset(preset);
                }
            }
        });
    });
}

fn draw_preview_scenario_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(4.0, 4.0);

        draw_section_header(ui, wb.tr(TrKey::UiPreviewScenarioTitle));

        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = Vec2::new(4.0, 4.0);
            for filter in ScenarioFilter::ALL {
                let active = wb.preview.scenario_filter == filter;
                let label = wb.tr(scenario_filter_tr_key(filter));
                let btn = egui::Button::new(
                    RichText::new(label)
                        .size(FONT_SIZE_SMALL)
                        .color(if active { TEXT_PRIMARY } else { TEXT_SECONDARY }),
                )
                .fill(if active { SELECTION_FILL } else { CARD_FILL })
                .stroke(Stroke::new(
                    1.0_f32,
                    if active { STATUS_WARN } else { STROKE_HAIRLINE },
                ))
                .rounding(Rounding::same(STUDIO_ROUNDING))
                .min_size(Vec2::new(0.0, 22.0));

                if ui.add(btn).clicked() {
                    wb.preview.set_scenario_filter(filter);
                }
            }
        });
    });
}

fn scenario_filter_tr_key(filter: ScenarioFilter) -> TrKey {
    match filter {
        ScenarioFilter::All => TrKey::UiScenarioAll,
        ScenarioFilter::Standing => TrKey::UiScenarioStanding,
        ScenarioFilter::Aiming => TrKey::UiScenarioAiming,
        ScenarioFilter::ItemUse => TrKey::UiScenarioItemUse,
        ScenarioFilter::Incap => TrKey::UiScenarioIncap,
        ScenarioFilter::PinnedLedge => TrKey::UiScenarioPinnedLedge,
        ScenarioFilter::Melee => TrKey::UiScenarioMelee,
        ScenarioFilter::Movement => TrKey::UiScenarioMovement,
    }
}

fn draw_preview_animation_catalog_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    let lang = wb.resolved_language;
    let total_count = wb.preview.total_sequence_count();

    // Collect filtered sequence metadata as lightweight owned tuples so we can mutate wb.preview
    // cleanly on click without borrow conflicts.
    let filtered: Vec<(String, i32, bool)> = wb
        .preview
        .filtered_sequences()
        .into_iter()
        .map(|e| (e.name.clone(), e.frame_count, e.is_looping))
        .collect();
    let shown_count = filtered.len();

    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        ui.horizontal(|ui| {
            draw_section_header(ui, wb.tr(TrKey::UiPreviewAnimTitle));
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                let shown_s = shown_count.to_string();
                let total_s = total_count.to_string();
                let count_text = tr_fmt(
                    lang,
                    TrKey::UiPreviewAnimCountFmt,
                    &[("shown", &shown_s), ("total", &total_s)],
                );
                ui.label(
                    RichText::new(count_text)
                        .size(10.5)
                        .color(TEXT_MUTED),
                );
            });
        });

        // Search input + Bind Pose reset button
        ui.allocate_ui_with_layout(
            Vec2::new(ui.available_width(), 24.0),
            egui::Layout::right_to_left(egui::Align::Center),
            |ui| {
                if ui
                    .add(secondary_button(wb.tr(TrKey::UiPreviewBindPose)))
                    .clicked()
                {
                    wb.preview.select_sequence(None);
                    wb.viewport.mark_pose_dirty();
                }
                let search_w = (ui.available_width() - 6.0).max(80.0);
                ui.add(
                    TextEdit::singleline(&mut wb.preview.search_query)
                        .hint_text(tr(lang, TrKey::UiViewportAnimSearchPlaceholder))
                        .desired_width(search_w),
                );
            },
        );

        // 11-category filter dropdown
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(wb.tr(TrKey::UiViewportAnimCategory))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            );
            let mut selected_cat = wb.preview.category_filter;
            ComboBox::from_id_salt("manikin_preview_anim_cat_combo")
                .width((ui.available_width() - 4.0).max(140.0))
                .selected_text(selected_cat.display_name(lang))
                .show_ui(ui, |ui| {
                    for cat in SourceAnimationCategory::ALL {
                        ui.selectable_value(&mut selected_cat, cat, cat.display_name(lang));
                    }
                });
            if selected_cat != wb.preview.category_filter {
                wb.preview.set_category_filter(selected_cat);
            }
        });

        // Virtualized scrollable sequence list (handles 1,000+ L4D2 sequences smoothly)
        let mut clicked_sequence: Option<String> = None;
        let selected_name = wb.preview.selected_sequence_name.clone();
        Frame::none()
            .fill(EXTREME_BG)
            .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
            .rounding(Rounding::same(STUDIO_ROUNDING))
            .inner_margin(Margin::symmetric(4.0, 4.0))
            .show(ui, |ui| {
                ui.set_width(ui.available_width());
                let row_h = 20.0;
                ScrollArea::vertical()
                    .id_salt("manikin_preview_anim_list_scroll")
                    .max_height(210.0)
                    .auto_shrink([false, false])
                    .show_rows(ui, row_h, filtered.len(), |ui, row_range| {
                        ui.spacing_mut().item_spacing.y = 1.0;
                        for idx in row_range {
                            let (ref seq_name, num_frames, is_looping) = filtered[idx];
                            let is_selected = selected_name
                                .as_deref()
                                .is_some_and(|s| s.eq_ignore_ascii_case(seq_name));
                            let suffix = if is_looping { "∞" } else { "" };
                            let label = format!("{seq_name}  ({num_frames}f{suffix})");
                            let resp = ui.selectable_label(
                                is_selected,
                                RichText::new(label)
                                    .size(FONT_SIZE_SMALL)
                                    .monospace()
                                    .color(if is_selected {
                                        TEXT_PRIMARY
                                    } else {
                                        TEXT_SECONDARY
                                    }),
                            );
                            if resp.clicked() {
                                clicked_sequence = Some(seq_name.clone());
                            }
                        }
                    });
            });

        if let Some(seq) = clicked_sequence {
            wb.preview.select_sequence(Some(seq));
            wb.viewport.mark_pose_dirty();
        }

        // Pose blend sliders: MoveYaw / BodyPitch / BodyYaw
        let mut move_yaw = wb.preview.move_yaw_deg;
        let mut body_pitch = wb.preview.body_pitch_deg;
        let mut body_yaw = wb.preview.body_yaw_deg;
        let mut blend_changed = false;

        ui.spacing_mut().slider_width = 140.0;
        let move_tip = tr(lang, TrKey::UiTipPreviewBlendMoveYaw);
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::UiPreviewBlendMoveYaw))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            )
            .on_hover_text(move_tip);
            if ui
                .add(
                    Slider::new(&mut move_yaw, -180.0..=180.0)
                        .step_by(1.0)
                        .fixed_decimals(0)
                        .suffix("°"),
                )
                .on_hover_text(move_tip)
                .changed()
            {
                blend_changed = true;
            }
        });
        let pitch_tip = tr(lang, TrKey::UiTipPreviewBlendBodyPitch);
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::UiPreviewBlendBodyPitch))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            )
            .on_hover_text(pitch_tip);
            if ui
                .add(
                    Slider::new(&mut body_pitch, -90.0..=90.0)
                        .step_by(1.0)
                        .fixed_decimals(0)
                        .suffix("°"),
                )
                .on_hover_text(pitch_tip)
                .changed()
            {
                blend_changed = true;
            }
        });
        let yaw_tip = tr(lang, TrKey::UiTipPreviewBlendBodyYaw);
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::UiPreviewBlendBodyYaw))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            )
            .on_hover_text(yaw_tip);
            if ui
                .add(
                    Slider::new(&mut body_yaw, -90.0..=90.0)
                        .step_by(1.0)
                        .fixed_decimals(0)
                        .suffix("°"),
                )
                .on_hover_text(yaw_tip)
                .changed()
            {
                blend_changed = true;
            }
        });

        if blend_changed {
            wb.preview
                .set_pose_blend_params(move_yaw, body_pitch, body_yaw);
            wb.viewport.mark_pose_dirty();
        }
    });
}

fn draw_preview_weapon_catalog_card(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    ui_state: &mut RightPanelUiState,
    actions: &mut Vec<StudioAction>,
) {
    let effective_weapon_id = wb
        .preview
        .resolve_effective_weapon_entry()
        .map(|e| e.id.clone());
    let needle = ui_state.weapon_search_query.trim().to_ascii_lowercase();
    let weapons: Vec<(String, String, bool)> = wb
        .preview
        .filtered_weapons()
        .into_iter()
        .filter(|w| {
            needle.is_empty()
                || w.display_name.to_ascii_lowercase().contains(&needle)
                || w.id.to_ascii_lowercase().contains(&needle)
        })
        .map(|w| {
            let is_third_party = !matches!(w.source, WeaponSource::OfficialL4d2Vpk { .. });
            (w.id.clone(), w.display_name.clone(), is_third_party)
        })
        .collect();

    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        ui.allocate_ui_with_layout(
            Vec2::new(ui.available_width(), 24.0),
            egui::Layout::right_to_left(egui::Align::Center),
            |ui| {
                let title = format!("{} ({})", wb.tr(TrKey::UiPreviewWeaponTitle), weapons.len());
                if ui
                    .add(secondary_button(wb.tr(TrKey::UiPreviewRefreshCatalog)))
                    .clicked()
                {
                    wb.sync_preview_catalogs();
                    wb.viewport.mark_pose_dirty();
                }
                ui.with_layout(egui::Layout::left_to_right(egui::Align::Center), |ui| {
                    draw_section_header(ui, &title);
                });
            },
        );

        // Auto-equip recommended weapon toggle
        let mut auto_equip = wb.preview.auto_equip_recommended_weapon;
        if ui
            .checkbox(&mut auto_equip, wb.tr(TrKey::UiPreviewAutoWeapon))
            .on_hover_text(wb.tr(TrKey::UiTipPreviewAutoWeapon))
            .changed()
        {
            wb.preview.set_auto_equip_recommended_weapon(auto_equip);
            wb.viewport.mark_pose_dirty();
        }

        // Load third-party .vpk / .mdl weapon trigger button
        if ui
            .add_sized(
                [ui.available_width(), 24.0],
                secondary_button(wb.tr(TrKey::UiPreviewLoadThirdPartyWeapon)),
            )
            .clicked()
        {
            actions.push(StudioAction::LoadThirdPartyWeaponDialog);
        }

        // Category selector + keyword filter
        ui.horizontal(|ui| {
            let all_label = wb.tr(TrKey::UiPreviewWeaponCatAll);
            let mut cat_filter = wb.preview.weapon_category_filter;
            let cat_text = cat_filter
                .map(weapon_category_label)
                .unwrap_or(all_label);
            ComboBox::from_id_salt("manikin_preview_weapon_cat_combo")
                .width(120.0)
                .selected_text(cat_text)
                .show_ui(ui, |ui| {
                    ui.selectable_value(&mut cat_filter, None, all_label);
                    for cat in WeaponCategory::ALL {
                        ui.selectable_value(
                            &mut cat_filter,
                            Some(cat),
                            weapon_category_label(cat),
                        );
                    }
                });
            if cat_filter != wb.preview.weapon_category_filter {
                wb.preview.weapon_category_filter = cat_filter;
            }

            ui.add(
                TextEdit::singleline(&mut ui_state.weapon_search_query)
                    .hint_text(wb.tr(TrKey::UiAssemblySearchPlaceholder))
                    .desired_width(ui.available_width()),
            );
        });

        // Scrollable official + third-party weapon/prop list
        let mut chosen: Option<Option<String>> = None;
        Frame::none()
            .fill(EXTREME_BG)
            .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
            .rounding(Rounding::same(STUDIO_ROUNDING))
            .inner_margin(Margin::symmetric(4.0, 4.0))
            .show(ui, |ui| {
                ui.set_width(ui.available_width());
                ScrollArea::vertical()
                    .id_salt("manikin_preview_weapon_list_scroll")
                    .max_height(155.0)
                    .auto_shrink([false, false])
                    .show(ui, |ui| {
                        ui.spacing_mut().item_spacing.y = 1.0;

                        let none_selected = effective_weapon_id.is_none();
                        if ui
                            .selectable_label(
                                none_selected,
                                RichText::new(wb.tr(TrKey::UiPreviewWeaponNone))
                                    .size(FONT_SIZE_SMALL)
                                    .color(if none_selected {
                                        TEXT_PRIMARY
                                    } else {
                                        TEXT_MUTED
                                    }),
                            )
                            .clicked()
                        {
                            chosen = Some(None);
                        }

                        for (id, display_name, is_third_party) in &weapons {
                            let is_sel = effective_weapon_id
                                .as_deref()
                                .is_some_and(|s| s.eq_ignore_ascii_case(id));
                            let label = if *is_third_party {
                                format!("[3P] {display_name}")
                            } else {
                                display_name.clone()
                            };
                            if ui
                                .selectable_label(
                                    is_sel,
                                    RichText::new(label)
                                        .size(FONT_SIZE_SMALL)
                                        .color(if is_sel {
                                            TEXT_PRIMARY
                                        } else if *is_third_party {
                                            STATUS_WARN
                                        } else {
                                            TEXT_SECONDARY
                                        }),
                                )
                                .clicked()
                            {
                                chosen = Some(Some(id.clone()));
                            }
                        }
                    });
            });

        if let Some(target_weapon) = chosen {
            wb.preview.select_weapon_manual(target_weapon);
            wb.preview.active_weapon_bundle = None;
            wb.viewport.mark_pose_dirty();
        }
    });
}

fn weapon_category_label(cat: WeaponCategory) -> &'static str {
    match cat {
        WeaponCategory::Rifle => "Rifle",
        WeaponCategory::Smg => "SMG",
        WeaponCategory::Shotgun => "Shotgun",
        WeaponCategory::Sniper => "Sniper",
        WeaponCategory::Pistol => "Pistol",
        WeaponCategory::Melee => "Melee",
        WeaponCategory::Throwable => "Throwable",
        WeaponCategory::MedicalItem => "Medical",
        WeaponCategory::WorldProp => "Prop",
    }
}

fn draw_preview_lighting_overlays_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    let lang = wb.resolved_language;
    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 4.0);

        draw_section_header(ui, tr(lang, TrKey::UiPreviewOverlaysTitle));

        // Lighting selector: Studio Indoor vs Outdoor Sunlight
        ui.columns(2, |cols| {
            cols[0].spacing_mut().button_padding = Vec2::new(4.0, 2.0);
            cols[1].spacing_mut().button_padding = Vec2::new(4.0, 2.0);
            for (idx, (mode, key)) in [
                (
                    PreviewLightingMode::StudioIndoor,
                    TrKey::UiViewportLightingStudioIndoor,
                ),
                (
                    PreviewLightingMode::OutdoorSunlight,
                    TrKey::UiViewportLightingOutdoor,
                ),
            ]
            .into_iter()
            .enumerate()
            {
                let active = wb.viewport.state.active_lighting == mode;
                let btn = egui::Button::new(
                    RichText::new(tr(lang, key))
                        .size(FONT_SIZE_SMALL)
                        .color(if active { TEXT_PRIMARY } else { TEXT_SECONDARY }),
                )
                .fill(if active { SELECTION_FILL } else { CARD_FILL })
                .stroke(Stroke::new(
                    1.0_f32,
                    if active { STATUS_WARN } else { STROKE_HAIRLINE },
                ))
                .rounding(Rounding::same(STUDIO_ROUNDING));

                if cols[idx]
                    .add_sized([cols[idx].available_width(), 22.0], btn)
                    .clicked()
                {
                    wb.viewport.state.active_lighting = mode;
                }
            }
        });

        // Debug & auxiliary overlays
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = Vec2::new(8.0, 3.0);
            ui.checkbox(
                &mut wb.viewport.state.show_proportion_cage,
                tr(lang, TrKey::UiViewportToggleCage72),
            )
            .on_hover_text(tr(lang, TrKey::UiTipOverlayCage72));
            ui.checkbox(
                &mut wb.viewport.state.show_skeleton_overlay,
                tr(lang, TrKey::UiViewportToggleSkeleton),
            )
            .on_hover_text(tr(lang, TrKey::UiTipOverlaySkeleton));
            ui.checkbox(
                &mut wb.viewport.state.show_attachment_axes,
                tr(lang, TrKey::UiViewportToggleAttachments),
            )
            .on_hover_text(tr(lang, TrKey::UiTipOverlayAttachments));
            ui.checkbox(
                &mut wb.viewport.state.show_jiggle_cones,
                tr(lang, TrKey::UiViewportToggleJiggleCones),
            )
            .on_hover_text(tr(lang, TrKey::UiTipOverlayJiggleCones));
            ui.checkbox(
                &mut wb.viewport.state.wireframe_overlay,
                tr(lang, TrKey::UiViewportToggleWireframe),
            )
            .on_hover_text(tr(lang, TrKey::UiTipOverlayWireframe));
        });
    });
}

// ============================================================================
// Mode 3: Full-Height Portrait Workshop
// ============================================================================

fn draw_portrait_workspace(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    textures: &StudioRenderTextures,
    actions: &mut Vec<StudioAction>,
) {
    draw_portrait_slots_grid_card(ui, wb, textures, actions);
    draw_portrait_capture_framing_card(ui, wb, actions);
    draw_portrait_backdrop_card(ui, wb);
}

fn draw_portrait_slots_grid_card(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    textures: &StudioRenderTextures,
    actions: &mut Vec<StudioAction>,
) {
    let lobby_title = wb.tr(TrKey::UiPortraitSlotLobby).to_owned();
    let select_title = wb.tr(TrKey::UiPortraitSlotSelect).to_owned();
    let hud_title = wb.tr(TrKey::UiPortraitSlotHudPanel).to_owned();
    let incap_title = wb.tr(TrKey::UiPortraitSlotIncap).to_owned();
    let replace_hud_label = wb.tr(TrKey::UiPortraitReplaceHudPanel).to_owned();
    let follow_main_label = wb.tr(TrKey::UiPortraitFollowMain).to_owned();
    let replace_incap_label = wb.tr(TrKey::UiPortraitReplaceIncap).to_owned();
    let clear_override_label = wb.tr(TrKey::UiPortraitClearOverride).to_owned();
    let has_custom_panel = wb.options.portrait_settings.use_custom_panel_image;
    let has_custom_incap = wb.options.portrait_settings.use_custom_incap_image;

    let mut clear_custom_panel = false;
    let mut clear_custom_incap = false;
    let lang = wb.resolved_language;
    let mut generate_vgui_changed = false;

    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 6.0);

        draw_section_header(ui, tr(lang, TrKey::UiTabVguiPortraits));

        // Relocated from Mode 1: auto-generate/export VGUI portraits toggle
        if ui
            .checkbox(
                &mut wb.options.generate_vgui_icons,
                tr(lang, TrKey::UiAssemblyGenerateVgui),
            )
            .on_hover_text(tr(lang, TrKey::UiTipGenerateVgui))
            .changed()
        {
            generate_vgui_changed = true;
        }

        let col_w = ((ui.available_width() - 8.0) / 2.0).max(110.0);
        let sq_side = (col_w - 16.0).clamp(84.0, 136.0);
        let wide_w = (col_w - 16.0).clamp(96.0, 144.0);
        let wide_h = (wide_w * 0.5).round();

        // Row 1: Lobby (256x256) | Select (256x256)
        ui.columns(2, |cols| {
            cols[0].spacing_mut().item_spacing = Vec2::new(4.0, 4.0);
            cols[1].spacing_mut().item_spacing = Vec2::new(4.0, 4.0);

            draw_portrait_slot_tile(
                &mut cols[0],
                &lobby_title,
                "256×256",
                Vec2::splat(sq_side),
                textures.portrait_lobby.map(|(id, _)| id),
                |_| {},
            );
            draw_portrait_slot_tile(
                &mut cols[1],
                &select_title,
                "256×256",
                Vec2::splat(sq_side),
                textures
                    .portrait_select
                    .or(textures.portrait_addonimage)
                    .map(|(id, _)| id),
                |_| {},
            );
        });

        // Row 2: HUD Panel (128x128) | Incap Monochrome (256x128)
        ui.columns(2, |cols| {
            cols[0].spacing_mut().item_spacing = Vec2::new(4.0, 4.0);
            cols[1].spacing_mut().item_spacing = Vec2::new(4.0, 4.0);

            draw_portrait_slot_tile(
                &mut cols[0],
                &hud_title,
                "128×128",
                Vec2::splat(sq_side),
                textures.portrait_panel.map(|(id, _)| id),
                |ui| {
                    ui.horizontal_wrapped(|ui| {
                        ui.spacing_mut().item_spacing = Vec2::new(4.0, 3.0);
                        ui.spacing_mut().button_padding = Vec2::new(5.0, 2.0);
                        if ui.add(secondary_button(&replace_hud_label)).clicked() {
                            actions.push(StudioAction::ChooseCustomPanelPortraitImageDialog);
                        }
                        if has_custom_panel
                            && ui.add(secondary_button(&follow_main_label)).clicked()
                        {
                            clear_custom_panel = true;
                        }
                    });
                },
            );

            draw_portrait_slot_tile(
                &mut cols[1],
                &incap_title,
                "256×128",
                Vec2::new(wide_w, wide_h),
                textures.portrait_incap.map(|(id, _)| id),
                |ui| {
                    // Pad vertical space slightly so the 2:1 incap slot stays visually balanced
                    let pad = ((sq_side - wide_h) * 0.5).max(0.0);
                    if pad > 2.0 {
                        ui.add_space(pad * 0.5);
                    }
                    ui.horizontal_wrapped(|ui| {
                        ui.spacing_mut().item_spacing = Vec2::new(4.0, 3.0);
                        ui.spacing_mut().button_padding = Vec2::new(5.0, 2.0);
                        if ui.add(secondary_button(&replace_incap_label)).clicked() {
                            actions.push(StudioAction::ChooseCustomIncapPortraitImageDialog);
                        }
                        if has_custom_incap
                            && ui.add(secondary_button(&clear_override_label)).clicked()
                        {
                            clear_custom_incap = true;
                        }
                    });
                },
            );
        });
    });

    if generate_vgui_changed {
        wb.sync_roster_matrix();
    }
    if clear_custom_panel {
        wb.portraits
            .clear_custom_panel_image(&mut wb.options.portrait_settings);
    }
    if clear_custom_incap {
        wb.portraits
            .clear_custom_incap_image(&mut wb.options.portrait_settings);
    }
}

fn draw_portrait_slot_tile(
    ui: &mut Ui,
    title: &str,
    dim_tag: &str,
    preview_size: Vec2,
    texture: Option<egui::TextureId>,
    footer: impl FnOnce(&mut Ui),
) {
    Frame::none()
        .fill(EXTREME_BG)
        .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
        .rounding(Rounding::same(STUDIO_ROUNDING))
        .inner_margin(Margin::same(6.0))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.spacing_mut().item_spacing = Vec2::new(4.0, 4.0);

            ui.horizontal(|ui| {
                ui.add(
                    egui::Label::new(
                        RichText::new(title)
                            .size(FONT_SIZE_SMALL)
                            .strong()
                            .color(TEXT_PRIMARY),
                    )
                    .truncate(),
                );
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ui.label(RichText::new(dim_tag).size(10.0).color(TEXT_MUTED));
                });
            });

            ui.vertical_centered(|ui| {
                if let Some(tex_id) = texture {
                    let img = egui::Image::from_texture(egui::load::SizedTexture::new(
                        tex_id,
                        preview_size,
                    ))
                    .rounding(Rounding::same(STUDIO_ROUNDING));
                    let resp = ui.add(img);
                    ui.painter().rect_stroke(
                        resp.rect,
                        Rounding::same(STUDIO_ROUNDING),
                        Stroke::new(1.0_f32, STROKE_HAIRLINE),
                    );
                } else {
                    let (rect, _) = ui.allocate_exact_size(preview_size, Sense::hover());
                    ui.painter()
                        .rect_filled(rect, Rounding::same(STUDIO_ROUNDING), CARD_FILL);
                    ui.painter().rect_stroke(
                        rect,
                        Rounding::same(STUDIO_ROUNDING),
                        Stroke::new(1.0_f32, STROKE_HAIRLINE),
                    );
                }
            });

            footer(ui);
        });
}

fn draw_portrait_capture_framing_card(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    actions: &mut Vec<StudioAction>,
) {
    let lang = wb.resolved_language;
    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);
        ui.spacing_mut().slider_width = 165.0;

        draw_section_header(ui, tr(lang, TrKey::UiPortraitSectionCapture));

        // Camera framing preset selector
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::PortraitFrameStandardBust))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            );
            let mut framing = wb.options.portrait_settings.camera_framing_preset;
            ComboBox::from_id_salt("manikin_portrait_framing_combo")
                .width((ui.available_width() - 4.0).max(140.0))
                .selected_text(portrait_framing_label(lang, framing))
                .show_ui(ui, |ui| {
                    for preset in PORTRAIT_FRAMING_PRESETS {
                        ui.selectable_value(
                            &mut framing,
                            preset,
                            portrait_framing_label(lang, preset),
                        );
                    }
                });
            if framing != wb.options.portrait_settings.camera_framing_preset {
                wb.options.portrait_settings.camera_framing_preset = framing;
                wb.portraits.mark_dirty();
            }
        });

        // Real-time Zoom / Pan X / Pan Y sliders (each on its own spacious row)
        let mut zoom = wb.options.portrait_settings.zoom;
        let mut pan_x = wb.options.portrait_settings.pan_x;
        let mut pan_y = wb.options.portrait_settings.pan_y;
        let mut framing_changed = false;

        let zoom_tip = tr(lang, TrKey::UiTipPortraitZoom);
        let pan_tip = tr(lang, TrKey::UiTipPortraitPan);
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::PortraitLabelZoom))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            )
            .on_hover_text(zoom_tip);
            if ui
                .add(
                    Slider::new(&mut zoom, 0.5..=2.5)
                        .step_by(0.05)
                        .fixed_decimals(2),
                )
                .on_hover_text(zoom_tip)
                .changed()
            {
                framing_changed = true;
            }
        });
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::PortraitLabelPanX))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            )
            .on_hover_text(pan_tip);
            if ui
                .add(
                    Slider::new(&mut pan_x, -0.5..=0.5)
                        .step_by(0.02)
                        .fixed_decimals(2),
                )
                .on_hover_text(pan_tip)
                .changed()
            {
                framing_changed = true;
            }
        });
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::PortraitLabelPanY))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            )
            .on_hover_text(pan_tip);
            if ui
                .add(
                    Slider::new(&mut pan_y, -0.5..=0.5)
                        .step_by(0.02)
                        .fixed_decimals(2),
                )
                .on_hover_text(pan_tip)
                .changed()
            {
                framing_changed = true;
            }
        });

        if framing_changed {
            wb.portraits
                .set_framing(zoom, pan_x, pan_y, &mut wb.options.portrait_settings);
        }

        // 2x2 Action buttons: Capture 3D / Reset Framing / Choose Image / Restore Auto 3D
        let can_capture = wb.viewport.state.has_model();
        let can_restore_auto =
            wb.options.portrait_settings.source_mode != PortraitSourceMode::Auto3D;
        let mut restore_clicked = false;
        let mut reset_clicked = false;

        ui.columns(2, |cols| {
            cols[0].spacing_mut().button_padding = Vec2::new(6.0, 3.0);
            cols[1].spacing_mut().button_padding = Vec2::new(6.0, 3.0);

            if cols[0]
                .add_enabled(
                    can_capture,
                    secondary_button(wb.tr(TrKey::PortraitBtnCapture3d))
                        .min_size(Vec2::new(cols[0].available_width(), 24.0)),
                )
                .clicked()
            {
                actions.push(StudioAction::Capture3DPortrait);
            }
            if cols[1]
                .add(
                    secondary_button(wb.tr(TrKey::UiPortraitResetFraming))
                        .min_size(Vec2::new(cols[1].available_width(), 24.0)),
                )
                .clicked()
            {
                reset_clicked = true;
            }
        });

        ui.columns(2, |cols| {
            cols[0].spacing_mut().button_padding = Vec2::new(6.0, 3.0);
            cols[1].spacing_mut().button_padding = Vec2::new(6.0, 3.0);

            if cols[0]
                .add(
                    secondary_button(wb.tr(TrKey::PortraitBtnChooseImage))
                        .min_size(Vec2::new(cols[0].available_width(), 24.0)),
                )
                .clicked()
            {
                actions.push(StudioAction::ChooseCustomPortraitImageDialog);
            }
            if cols[1]
                .add_enabled(
                    can_restore_auto,
                    secondary_button(wb.tr(TrKey::UiPortraitRestoreAuto3d))
                        .min_size(Vec2::new(cols[1].available_width(), 24.0)),
                )
                .clicked()
            {
                restore_clicked = true;
            }
        });

        if reset_clicked {
            wb.portraits
                .reset_framing(&mut wb.options.portrait_settings);
        }
        if restore_clicked {
            wb.portraits
                .restore_auto_3d_main(&mut wb.options.portrait_settings);
        }
    });
}

fn draw_portrait_backdrop_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    let lang = wb.resolved_language;
    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        draw_section_header(ui, tr(lang, TrKey::UiPortraitSectionBackdrop));

        let active_bg = wb.options.portrait_settings.background_preset;
        let custom_rgb = wb.portraits.custom_rgb;
        let mut next_bg = active_bg;

        // 2-column visual swatch palette for all 6 presets
        for pair in PORTRAIT_BG_PRESETS.chunks(2) {
            ui.columns(2, |cols| {
                for (idx, &preset) in pair.iter().enumerate() {
                    let selected = active_bg == preset;
                    let swatch_color = portrait_preset_swatch_color(preset, custom_rgb);
                    let label = portrait_bg_label(lang, preset);

                    let frame = Frame::none()
                        .fill(if selected { SELECTION_FILL } else { EXTREME_BG })
                        .stroke(Stroke::new(
                            1.0_f32,
                            if selected {
                                STATUS_WARN
                            } else {
                                STROKE_HAIRLINE
                            },
                        ))
                        .rounding(Rounding::same(STUDIO_ROUNDING))
                        .inner_margin(Margin::symmetric(6.0, 4.0));

                    let resp = frame
                        .show(&mut cols[idx], |ui| {
                            ui.set_width(ui.available_width());
                            ui.horizontal(|ui| {
                                ui.spacing_mut().item_spacing.x = 6.0;
                                let (sw_rect, _) =
                                    ui.allocate_exact_size(Vec2::splat(13.0), Sense::hover());
                                if preset == PortraitBackgroundPreset::Transparent {
                                    paint_checker_swatch(ui.painter(), sw_rect);
                                } else {
                                    ui.painter().rect_filled(
                                        sw_rect,
                                        Rounding::same(1.5),
                                        swatch_color,
                                    );
                                }
                                ui.painter().rect_stroke(
                                    sw_rect,
                                    Rounding::same(1.5),
                                    Stroke::new(1.0_f32, STROKE_HAIRLINE),
                                );
                                ui.add(
                                    egui::Label::new(
                                        RichText::new(label)
                                            .size(FONT_SIZE_SMALL)
                                            .color(if selected {
                                                TEXT_PRIMARY
                                            } else {
                                                TEXT_SECONDARY
                                            }),
                                    )
                                    .truncate(),
                                );
                            });
                        })
                        .response
                        .interact(Sense::click());

                    if resp.clicked() && !selected {
                        next_bg = preset;
                    }
                }
            });
        }

        if next_bg != active_bg {
            wb.portraits
                .set_background_preset(next_bg, &mut wb.options.portrait_settings);
        }

        // Inline custom RGB color picker when SolidColor is active
        if wb.options.portrait_settings.background_preset == PortraitBackgroundPreset::SolidColor {
            ui.horizontal(|ui| {
                ui.label(
                    RichText::new(wb.tr(TrKey::UiPortraitCustomColor))
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_SECONDARY),
                );
                let mut rgb = wb.portraits.custom_rgb;
                if ui.color_edit_button_srgb(&mut rgb).changed() {
                    wb.portraits
                        .set_custom_rgb(rgb, &mut wb.options.portrait_settings);
                }
                ui.label(
                    RichText::new(format!("#{:02X}{:02X}{:02X}", rgb[0], rgb[1], rgb[2]))
                        .monospace()
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_MUTED),
                );
            });
        }

        if ui
            .checkbox(
                &mut wb.options.portrait_settings.apply_incap_injured_tint,
                tr(lang, TrKey::PortraitOptApplyIncapTint),
            )
            .on_hover_text(tr(lang, TrKey::UiTipPortraitIncapTint))
            .changed()
        {
            wb.portraits.mark_dirty();
        }
    });
}

fn portrait_preset_swatch_color(preset: PortraitBackgroundPreset, custom_rgb: [u8; 3]) -> Color32 {
    match preset {
        PortraitBackgroundPreset::SurvivalColdSteel => Color32::from_rgb(0x36, 0x45, 0x54),
        PortraitBackgroundPreset::WarmAmberBacklight => Color32::from_rgb(0x9A, 0x62, 0x26),
        PortraitBackgroundPreset::DeepTealNightFog => Color32::from_rgb(0x1D, 0x4B, 0x52),
        PortraitBackgroundPreset::CrimsonAlert => Color32::from_rgb(0x8C, 0x22, 0x26),
        PortraitBackgroundPreset::SolidColor => {
            Color32::from_rgb(custom_rgb[0], custom_rgb[1], custom_rgb[2])
        }
        PortraitBackgroundPreset::Transparent => Color32::TRANSPARENT,
    }
}

fn paint_checker_swatch(painter: &egui::Painter, rect: egui::Rect) {
    let half = rect.size() * 0.5;
    let c_light = Color32::from_rgb(0x78, 0x7A, 0x7E);
    let c_dark = Color32::from_rgb(0x3A, 0x3C, 0x40);
    for gy in 0..2 {
        for gx in 0..2 {
            let cell = egui::Rect::from_min_size(
                rect.min + Vec2::new(gx as f32 * half.x, gy as f32 * half.y),
                half,
            );
            painter.rect_filled(
                cell,
                Rounding::ZERO,
                if (gx + gy) % 2 == 0 { c_light } else { c_dark },
            );
        }
    }
}

// ============================================================================
// Mode 4: Full-Height Voice Workshop
// ============================================================================

fn draw_voice_workspace(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    actions: &mut Vec<StudioAction>,
) {
    // Card 1: Tri-state segmented mode selector + target survivor badge
    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        ui.horizontal(|ui| {
            draw_section_header(ui, wb.tr(TrKey::PanelVoicePack));
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                ui.label(
                    RichText::new(wb.active_survivor.display_name())
                        .size(FONT_SIZE_SMALL)
                        .strong()
                        .color(STATUS_WARN),
                );
            });
        });

        let current_mode = wb.voice_mode;
        let seg_gap = 4.0;
        let seg_w = ((ui.available_width() - seg_gap * 2.0) / 3.0).max(60.0);
        let mut next_mode = current_mode;

        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = seg_gap;
            for (mode, key, tip_key) in [
                (
                    VoiceSelectionMode::Original,
                    TrKey::UiVoiceModeOriginal,
                    TrKey::UiTipVoiceModeOriginal,
                ),
                (
                    VoiceSelectionMode::Preset,
                    TrKey::UiVoiceModePreset,
                    TrKey::UiTipVoiceModePreset,
                ),
                (
                    VoiceSelectionMode::CustomFolder,
                    TrKey::UiVoiceModeCustomFolder,
                    TrKey::UiTipVoiceModeCustom,
                ),
            ] {
                let selected = current_mode == mode;
                let btn = egui::Button::new(
                    RichText::new(wb.tr(key))
                        .size(FONT_SIZE_SMALL)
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
                .min_size(Vec2::new(seg_w, 26.0));
                if ui.add(btn).on_hover_text(wb.tr(tip_key)).clicked() {
                    next_mode = mode;
                }
            }
        });

        if next_mode != current_mode {
            wb.set_voice_mode(next_mode);
        }

        if wb.voice_mode != VoiceSelectionMode::Original {
            let embed_label = tr(wb.resolved_language, TrKey::VoiceOptEmbedInCharacterVpk);
            ui.checkbox(&mut wb.options.embed_voice_in_vpk, embed_label)
                .on_hover_text(tr(wb.resolved_language, TrKey::UiTipVoiceEmbedVpk));
        }
    });

    // Card 2: Mode-specific full-height workshop body
    match wb.voice_mode {
        VoiceSelectionMode::Original => {
            card_frame().show(ui, |ui| {
                ui.set_width(ui.available_width());
                ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);
                ui.add(
                    egui::Label::new(
                        RichText::new(wb.tr(TrKey::VoicePresetNoneDesc))
                            .size(FONT_SIZE_SMALL)
                            .color(TEXT_SECONDARY),
                    )
                    .wrap(),
                );
            });
        }
        VoiceSelectionMode::Preset => {
            draw_voice_presets_card_list(ui, wb);
        }
        VoiceSelectionMode::CustomFolder => {
            draw_voice_custom_folder_card(ui, wb, actions);
        }
    }
}

fn draw_voice_presets_card_list(ui: &mut Ui, wb: &mut WorkbenchState) {
    let items: Vec<crate::state::VoicePresetDisplayItem> = wb
        .voice_audition
        .list_presets_for_survivor(wb.resolved_language, wb.active_survivor)
        .into_iter()
        .filter(|i| i.id != VoicePresetId::None)
        .collect();
    let active_id = wb.options.voice_preset_id;
    let is_playing = wb.voice_audition.is_playing();
    let playing_preset = match wb.voice_audition.status() {
        VoiceAuditionStatus::Playing { preset, .. } => Some(*preset),
        _ => None,
    };
    let active_item = items.iter().find(|i| i.id == active_id);
    let (global_status, global_status_color) = voice_status_badge(wb, active_item);

    let mut select_preset: Option<VoicePresetId> = None;
    let mut audition_preset: Option<VoicePresetId> = None;
    let mut stop_clicked = false;

    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        ui.horizontal(|ui| {
            draw_section_header(ui, wb.tr(TrKey::UiVoiceSectionPresets));
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                ui.label(
                    RichText::new(&global_status)
                        .size(FONT_SIZE_SMALL)
                        .color(global_status_color),
                );
            });
        });

        let play_text = wb.tr(TrKey::UiVoiceBtnAudition).to_owned();
        let stop_text = wb.tr(TrKey::VoiceBtnStopPreview).to_owned();
        let cached_tag = wb.tr(TrKey::VoiceStatusCached).to_owned();

        for item in &items {
            let selected = item.id == active_id;
            let this_playing = is_playing && playing_preset == Some(item.id);
            let card_border = if selected {
                ACCENT_CRIMSON
            } else {
                STROKE_HAIRLINE
            };

            let resp = Frame::none()
                .fill(if selected { SELECTION_FILL } else { EXTREME_BG })
                .stroke(Stroke::new(1.0_f32, card_border))
                .rounding(Rounding::same(STUDIO_ROUNDING))
                .inner_margin(Margin::symmetric(8.0, 6.0))
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.spacing_mut().item_spacing = Vec2::new(6.0, 3.0);

                    ui.horizontal(|ui| {
                        let dot_color = if selected {
                            ACCENT_CRIMSON
                        } else if item.preview_cached || item.pack_cached {
                            STATUS_OK
                        } else {
                            TEXT_MUTED
                        };
                        let (dot_rect, _) =
                            ui.allocate_exact_size(Vec2::splat(7.0), Sense::hover());
                        ui.painter()
                            .circle_filled(dot_rect.center(), 3.2, dot_color);

                        ui.add(
                            egui::Label::new(
                                RichText::new(&item.display_name)
                                    .size(FONT_SIZE_SMALL)
                                    .strong()
                                    .color(if selected {
                                        TEXT_PRIMARY
                                    } else {
                                        TEXT_BODY_WARM
                                    }),
                            )
                            .truncate(),
                        );

                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            let btn_label = if this_playing {
                                format!("■ {stop_text}")
                            } else {
                                format!("▶ {play_text}")
                            };
                            let btn = secondary_button(btn_label).min_size(Vec2::new(56.0, 20.0));
                            if ui.add(btn).clicked() {
                                if this_playing {
                                    stop_clicked = true;
                                } else {
                                    select_preset = Some(item.id);
                                    audition_preset = Some(item.id);
                                }
                            }
                            if item.preview_cached || item.pack_cached {
                                ui.label(
                                    RichText::new(&cached_tag)
                                        .size(10.0)
                                        .color(STATUS_OK),
                                );
                            }
                        });
                    });

                    ui.add(
                        egui::Label::new(
                            RichText::new(&item.description)
                                .size(FONT_SIZE_SMALL)
                                .color(TEXT_SECONDARY),
                        )
                        .wrap(),
                    );
                })
                .response
                .interact(Sense::click());

            if resp.clicked() && !selected {
                select_preset = Some(item.id);
            }
        }
    });

    if let Some(id) = select_preset {
        wb.set_voice_preset(id);
    }
    if stop_clicked {
        wb.voice_audition.stop_playback();
    } else if let Some(id) = audition_preset {
        wb.voice_audition.audition_preview(id, wb.active_survivor);
    }
}

fn draw_voice_custom_folder_card(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    actions: &mut Vec<StudioAction>,
) {
    let selected_dir = wb.options.custom_voice_dir.clone();
    let mut clear_clicked = false;

    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 6.0);

        draw_section_header(ui, wb.tr(TrKey::UiVoiceSectionCustom));

        if let Some(ref dir) = selected_dir {
            let full_path = dir.display().to_string();
            let compact_path = compact_folder_label(dir);

            Frame::none()
                .fill(NOTICE_CARD_FILL)
                .stroke(Stroke::new(1.0_f32, NOTICE_CARD_BORDER))
                .rounding(Rounding::same(STUDIO_ROUNDING))
                .inner_margin(Margin::symmetric(8.0, 5.0))
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.add(
                        egui::Label::new(
                            RichText::new(compact_path)
                                .monospace()
                                .size(FONT_SIZE_SMALL)
                                .color(TEXT_BODY_WARM),
                        )
                        .truncate(),
                    )
                    .on_hover_text(&full_path);
                });

            ui.columns(3, |cols| {
                cols[0].spacing_mut().button_padding = Vec2::new(4.0, 3.0);
                cols[1].spacing_mut().button_padding = Vec2::new(4.0, 3.0);
                cols[2].spacing_mut().button_padding = Vec2::new(4.0, 3.0);

                if cols[0]
                    .add(
                        secondary_button(wb.tr(TrKey::UiVoiceCustomChooseFolder))
                            .min_size(Vec2::new(cols[0].available_width(), 24.0)),
                    )
                    .clicked()
                {
                    actions.push(StudioAction::ChooseCustomVoiceFolderDialog);
                }
                if cols[1]
                    .add(
                        secondary_button(wb.tr(TrKey::UiVoiceCustomOpenFolder))
                            .min_size(Vec2::new(cols[1].available_width(), 24.0)),
                    )
                    .clicked()
                {
                    actions.push(StudioAction::OpenCustomVoiceFolder(dir.clone()));
                }
                if cols[2]
                    .add(
                        secondary_button(wb.tr(TrKey::UiVoiceCustomClearFolder))
                            .min_size(Vec2::new(cols[2].available_width(), 24.0)),
                    )
                    .clicked()
                {
                    clear_clicked = true;
                }
            });

            if clear_clicked {
                wb.set_custom_voice_dir(None);
                return;
            }

            let mut can_audition = false;
            match wb.voice_audition.custom_scan_state() {
                CustomVoiceScanState::Idle => {
                    wb.voice_audition
                        .scan_custom_folder_async(dir.clone(), wb.active_survivor);
                    ui.label(
                        RichText::new(wb.tr(TrKey::UiVoiceCustomScanning))
                            .size(FONT_SIZE_SMALL)
                            .color(STATUS_WARN),
                    );
                }
                CustomVoiceScanState::Scanning { .. } => {
                    ui.label(
                        RichText::new(wb.tr(TrKey::UiVoiceCustomScanning))
                            .size(FONT_SIZE_SMALL)
                            .color(STATUS_WARN),
                    );
                }
                CustomVoiceScanState::Ready(scan) => {
                    if scan.entries.is_empty() {
                        Frame::none()
                            .fill(SELECTION_FILL)
                            .stroke(Stroke::new(1.0_f32, ACCENT_CRIMSON_SOFT_BORDER))
                            .rounding(Rounding::same(STUDIO_ROUNDING))
                            .inner_margin(Margin::symmetric(8.0, 6.0))
                            .show(ui, |ui| {
                                ui.set_width(ui.available_width());
                                ui.add(
                                    egui::Label::new(
                                        RichText::new(wb.tr(TrKey::UiVoiceCustomEmptyWarning))
                                            .size(FONT_SIZE_SMALL)
                                            .color(STATUS_ERROR),
                                    )
                                    .wrap(),
                                );
                            });
                    } else {
                        can_audition = true;
                        let matched = scan.entries.len();
                        let total_s = matched.to_string();
                        let wav_s = scan.wav_count.to_string();
                        let flac_s = scan.flac_count.to_string();
                        let ogg_s = scan.ogg_count.to_string();
                        let mp3_s = scan.mp3_count.to_string();
                        let summary = tr_fmt(
                            wb.resolved_language,
                            TrKey::UiVoiceCustomScanSummary,
                            &[
                                ("count", &total_s),
                                ("wav", &wav_s),
                                ("flac", &flac_s),
                                ("ogg", &ogg_s),
                                ("mp3", &mp3_s),
                            ],
                        );
                        // Approximate survivor core line coverage bar (typical core pack ~120 lines)
                        let coverage_frac = (matched as f32 / 120.0).clamp(0.04, 1.0);

                        Frame::none()
                            .fill(EXTREME_BG)
                            .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
                            .rounding(Rounding::same(STUDIO_ROUNDING))
                            .inner_margin(Margin::symmetric(8.0, 6.0))
                            .show(ui, |ui| {
                                ui.set_width(ui.available_width());
                                ui.spacing_mut().item_spacing.y = 4.0;

                                ui.add(
                                    egui::Label::new(
                                        RichText::new(summary)
                                            .size(FONT_SIZE_SMALL)
                                            .strong()
                                            .color(STATUS_OK),
                                    )
                                    .wrap(),
                                );
                                ui.add(
                                    ProgressBar::new(coverage_frac)
                                        .desired_height(4.0)
                                        .fill(STATUS_OK)
                                        .rounding(Rounding::same(1.0)),
                                );
                                ui.add(
                                    egui::Label::new(
                                        RichText::new(
                                            wb.tr(TrKey::UiVoiceCustomTranscodeReady),
                                        )
                                        .size(FONT_SIZE_SMALL)
                                        .color(TEXT_BODY_WARM),
                                    )
                                    .wrap(),
                                );
                                ui.add(
                                    egui::Label::new(
                                        RichText::new(
                                            wb.tr(TrKey::UiVoiceCustomFallbackHint),
                                        )
                                        .size(FONT_SIZE_SMALL)
                                        .color(TEXT_MUTED),
                                    )
                                    .wrap(),
                                );
                            });
                    }
                }
                CustomVoiceScanState::Error { message, .. } => {
                    ui.add(
                        egui::Label::new(
                            RichText::new(message)
                                .size(FONT_SIZE_SMALL)
                                .color(STATUS_ERROR),
                        )
                        .wrap(),
                    );
                }
            }

            let is_playing = wb.voice_audition.is_playing();
            ui.horizontal_wrapped(|ui| {
                let btn_label = if is_playing {
                    format!("■ {}", wb.tr(TrKey::VoiceBtnStopPreview))
                } else {
                    format!("▶ {}", wb.tr(TrKey::UiVoiceCustomBtnAudition))
                };
                if ui
                    .add_enabled(can_audition || is_playing, secondary_button(btn_label))
                    .clicked()
                {
                    if is_playing {
                        wb.voice_audition.stop_playback();
                    } else {
                        wb.voice_audition
                            .audition_custom_folder(dir.clone(), wb.active_survivor);
                    }
                }

                if is_playing {
                    ui.label(
                        RichText::new(wb.tr(TrKey::UiVoiceStatusPlaying))
                            .size(FONT_SIZE_SMALL)
                            .color(STATUS_OK),
                    );
                } else if matches!(
                    wb.voice_audition.status(),
                    VoiceAuditionStatus::Error { .. }
                ) {
                    ui.label(
                        RichText::new(wb.tr(TrKey::UiVoiceStatusError))
                            .size(FONT_SIZE_SMALL)
                            .color(STATUS_ERROR),
                    );
                }
            });
        } else {
            if ui
                .add(
                    secondary_button(wb.tr(TrKey::UiVoiceCustomChooseFolder))
                        .min_size(Vec2::new(ui.available_width(), 28.0)),
                )
                .clicked()
            {
                actions.push(StudioAction::ChooseCustomVoiceFolderDialog);
            }
            ui.add(
                egui::Label::new(
                    RichText::new(wb.tr(TrKey::UiVoiceCustomNoFolderSelected))
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_SECONDARY),
                )
                .wrap(),
            );
        }
    });
}

fn compact_folder_label(path: &std::path::Path) -> String {
    let mut parts: Vec<String> = path
        .components()
        .map(|c| c.as_os_str().to_string_lossy().into_owned())
        .collect();
    if parts.len() <= 3 {
        return path.display().to_string();
    }
    let tail = parts.split_off(parts.len() - 2);
    format!(".../{}", tail.join("/"))
}

fn voice_status_badge(
    wb: &WorkbenchState,
    active_item: Option<&crate::state::VoicePresetDisplayItem>,
) -> (String, Color32) {
    match wb.voice_audition.status() {
        VoiceAuditionStatus::Playing { .. } => {
            (wb.tr(TrKey::UiVoiceStatusPlaying).to_owned(), STATUS_OK)
        }
        VoiceAuditionStatus::Downloading { .. } => {
            (wb.tr(TrKey::VoiceStatusDownloading).to_owned(), STATUS_WARN)
        }
        VoiceAuditionStatus::Error { .. } => {
            (wb.tr(TrKey::UiVoiceStatusError).to_owned(), STATUS_ERROR)
        }
        VoiceAuditionStatus::Cached { .. } => {
            (wb.tr(TrKey::VoiceStatusCached).to_owned(), STATUS_OK)
        }
        VoiceAuditionStatus::Idle => {
            if wb.options.voice_preset_id == VoicePresetId::None {
                (wb.tr(TrKey::VoiceStatusReady).to_owned(), TEXT_MUTED)
            } else if active_item.is_some_and(|i| i.preview_cached || i.pack_cached) {
                (
                    wb.tr(TrKey::UiVoiceStatusBundledIntoVpk).to_owned(),
                    STATUS_OK,
                )
            } else {
                (
                    wb.tr(TrKey::VoiceStatusNotDownloaded).to_owned(),
                    STATUS_WARN,
                )
            }
        }
    }
}

// ============================================================================
// Mode 5: Full-Height Export, Environment Doctor, Conflicts & Live Build Log
// ============================================================================

fn draw_export_workspace(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    actions: &mut Vec<StudioAction>,
) {
    draw_addon_metadata_card(ui, wb);
    draw_export_actions_card(ui, wb, actions);
    draw_export_environment_card(ui, wb, actions);
    draw_export_conflicts_card(ui, wb, actions);
    draw_export_build_log_card(ui, wb);
}

fn draw_export_actions_card(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    actions: &mut Vec<StudioAction>,
) {
    let can_export = wb.loaded_scene.is_some() && !wb.is_busy;
    let bound_count = wb.roster.enabled_bound_count();
    let lang = wb.resolved_language;

    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        draw_section_header(ui, tr(lang, TrKey::UiExportSectionActions));

        // Primary CTA: Export Single VPK for active survivor
        let single_label = format!(
            "{} ({})",
            tr(lang, TrKey::ToolbarExportVpk),
            wb.active_survivor.display_name()
        );
        if ui
            .add_enabled_ui(can_export, |ui| {
                add_primary_cta_button(ui, Vec2::new(ui.available_width(), 32.0), &single_label)
                    .on_hover_text(tr(lang, TrKey::UiTipExportSingle))
            })
            .inner
            .clicked()
        {
            actions.push(StudioAction::ExportSingleVpkDialog);
        }

        // Secondary 2-column row: Export all 8 | Export roster (clean labels, detailed hover tooltips)
        let all_eight_label = tr(lang, TrKey::UiExportAllEightBtn).to_owned();
        let roster_label = format!("{} ({bound_count}/8)", tr(lang, TrKey::UiFooterExportRoster));
        ui.columns(2, |cols| {
            cols[0].spacing_mut().button_padding = Vec2::new(4.0, 3.0);
            cols[1].spacing_mut().button_padding = Vec2::new(4.0, 3.0);

            if cols[0]
                .add_enabled_ui(can_export, |ui| {
                    ui.add_sized(
                        [ui.available_width(), 26.0],
                        secondary_button(&all_eight_label),
                    )
                    .on_hover_text(tr(lang, TrKey::UiTipExportAllEight))
                })
                .inner
                .clicked()
            {
                actions.push(StudioAction::ExportAllEightDialog);
            }

            if cols[1]
                .add_enabled_ui(bound_count > 0 && !wb.is_busy, |ui| {
                    ui.add_sized(
                        [ui.available_width(), 26.0],
                        secondary_button(&roster_label),
                    )
                    .on_hover_text(tr(lang, TrKey::UiTipExportRoster))
                })
                .inner
                .clicked()
            {
                actions.push(StudioAction::ExportRosterBatchDialog);
            }
        });

        // Auto-install into L4D2 addons/ switch
        ui.checkbox(
            &mut wb.install_after_export,
            tr(lang, TrKey::UiExportAutoInstallToggle),
        )
        .on_hover_text(tr(lang, TrKey::UiTipExportAutoInstall));

        // Relocated from Mode 1: Model compiler backend selector (Auto / nekomdl / studiomdl)
        let compiler_tip = tr(lang, TrKey::UiTipCompilerSelect);
        ui.horizontal(|ui| {
            ui.label(
                RichText::new(tr(lang, TrKey::UiAssemblyCompiler))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_SECONDARY),
            )
            .on_hover_text(compiler_tip);
            let mut compiler = wb.options.preferred_compiler;
            let compiler_label = |c: CompilerKind| match c {
                CompilerKind::Auto => tr(lang, TrKey::UiCompilerAuto),
                CompilerKind::NekoMdl => tr(lang, TrKey::UiCompilerNekomdl),
                CompilerKind::StudioMdl => tr(lang, TrKey::UiCompilerStudiomdl),
            };
            ComboBox::from_id_salt("manikin_export_compiler_combo")
                .width((ui.available_width() - 4.0).max(140.0))
                .selected_text(compiler_label(compiler))
                .show_ui(ui, |ui| {
                    for kind in [
                        CompilerKind::Auto,
                        CompilerKind::NekoMdl,
                        CompilerKind::StudioMdl,
                    ] {
                        ui.selectable_value(&mut compiler, kind, compiler_label(kind));
                    }
                })
                .response
                .on_hover_text(compiler_tip);
            if compiler != wb.options.preferred_compiler {
                wb.options.preferred_compiler = compiler;
                wb.sync_roster_matrix();
            }
        });

        // Progress bar + status line
        let progress_frac = (wb.progress_percent.clamp(0, 100) as f32) / 100.0;
        ui.add(
            ProgressBar::new(if wb.is_busy {
                progress_frac.max(0.05)
            } else {
                progress_frac
            })
            .desired_height(3.0)
            .fill(PRIMARY_BTN_FILL)
            .rounding(Rounding::ZERO),
        );

        let (status_line, status_color) = if !wb.status_message.trim().is_empty() {
            (
                wb.status_message.clone(),
                if wb.is_busy { STATUS_WARN } else { TEXT_MUTED },
            )
        } else if wb.is_busy {
            (wb.tr(TrKey::UiFooterWorking).to_owned(), STATUS_WARN)
        } else {
            (wb.tr(TrKey::UiFooterReady).to_owned(), TEXT_MUTED)
        };
        ui.add(
            egui::Label::new(
                RichText::new(status_line)
                    .size(FONT_SIZE_SMALL)
                    .color(status_color),
            )
            .wrap(),
        );
    });
}

fn draw_export_environment_card(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    actions: &mut Vec<StudioAction>,
) {
    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        ui.horizontal(|ui| {
            draw_section_header(ui, wb.tr(TrKey::UiTabEnvironment));
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                if ui
                    .add_enabled(
                        !wb.is_busy,
                        secondary_button(wb.tr(TrKey::EnvActionRetryCheck)),
                    )
                    .clicked()
                {
                    wb.trigger_environment_scan();
                }
            });
        });

        if let Some(report) = wb.env_report.as_ref() {
            let err_count = report.error_count();
            let warn_count = report.warning_count();
            let headline = if err_count > 0 {
                let e = err_count.to_string();
                tr_fmt(wb.resolved_language, TrKey::EnvHeadlineError, &[("errors", &e)])
            } else if warn_count > 0 {
                let w = warn_count.to_string();
                tr_fmt(
                    wb.resolved_language,
                    TrKey::EnvHeadlineWarning,
                    &[("warnings", &w)],
                )
            } else {
                wb.tr(TrKey::EnvHeadlinePass).to_owned()
            };
            ui.add(
                egui::Label::new(
                    RichText::new(headline)
                        .size(FONT_SIZE_SMALL)
                        .strong()
                        .color(if err_count > 0 {
                            STATUS_ERROR
                        } else if warn_count > 0 {
                            STATUS_WARN
                        } else {
                            STATUS_OK
                        }),
                )
                .wrap(),
            );

            Frame::none()
                .fill(EXTREME_BG)
                .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
                .rounding(Rounding::same(STUDIO_ROUNDING))
                .inner_margin(Margin::symmetric(7.0, 5.0))
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.spacing_mut().item_spacing = Vec2::new(5.0, 4.0);
                    for check in &report.checks {
                        let (badge, color) = match check.status {
                            DoctorStatus::Pass => (wb.tr(TrKey::EnvStatusPass), STATUS_OK),
                            DoctorStatus::Warning => (wb.tr(TrKey::EnvStatusWarn), STATUS_WARN),
                            DoctorStatus::Error => (wb.tr(TrKey::EnvStatusFail), STATUS_ERROR),
                        };
                        ui.horizontal_wrapped(|ui| {
                            status_pill(ui, badge, color);
                            ui.label(
                                RichText::new(&check.title)
                                    .size(FONT_SIZE_SMALL)
                                    .strong()
                                    .color(TEXT_PRIMARY),
                            );
                            ui.label(
                                RichText::new(&check.summary)
                                    .size(FONT_SIZE_SMALL)
                                    .color(TEXT_SECONDARY),
                            );
                        });
                    }
                });
        } else {
            ui.label(
                RichText::new(wb.tr(TrKey::UiFooterWorking))
                    .size(FONT_SIZE_SMALL)
                    .color(TEXT_MUTED),
            );
        }

        // Collapsible custom tool paths (Unity / L4D2 / nekomdl.exe)
        egui::CollapsingHeader::new(
            RichText::new(wb.tr(TrKey::UiEnvCustomPathsTitle))
                .size(FONT_SIZE_SMALL)
                .color(TEXT_SECONDARY),
        )
        .id_salt("manikin_export_custom_paths")
        .default_open(false)
        .show(ui, |ui| {
            let auto_label = wb.tr(TrKey::UiEnvPathAutoDetected);
            let browse_label = wb.tr(TrKey::UiEnvPathBrowse);

            let unity_display = wb
                .custom_unity_exe_path
                .as_ref()
                .map(|p| p.display().to_string())
                .or_else(|| {
                    wb.env_report
                        .as_ref()
                        .and_then(|r| r.unity_editor_path.clone())
                })
                .unwrap_or_else(|| auto_label.to_owned());

            let l4d2_display = wb
                .custom_l4d2_root
                .as_ref()
                .map(|p| p.display().to_string())
                .or_else(|| {
                    wb.env_info
                        .as_ref()
                        .and_then(|i| i.l4d2_root_path.clone())
                })
                .unwrap_or_else(|| auto_label.to_owned());

            let nekomdl_display = wb
                .custom_nekomdl_path
                .as_ref()
                .map(|p| p.display().to_string())
                .or_else(|| wb.env_info.as_ref().and_then(|i| i.neko_mdl_path.clone()))
                .unwrap_or_else(|| auto_label.to_owned());

            draw_tool_path_row(
                ui,
                wb.tr(TrKey::UiEnvPathUnity),
                &unity_display,
                browse_label,
                StudioAction::BrowseCustomUnityExeDialog,
                actions,
            );
            draw_tool_path_row(
                ui,
                wb.tr(TrKey::UiEnvPathL4d2),
                &l4d2_display,
                browse_label,
                StudioAction::BrowseCustomL4d2RootDialog,
                actions,
            );
            draw_tool_path_row(
                ui,
                wb.tr(TrKey::UiEnvPathNekomdl),
                &nekomdl_display,
                browse_label,
                StudioAction::BrowseCustomNekomdlDialog,
                actions,
            );
        });
    });
}

fn draw_tool_path_row(
    ui: &mut Ui,
    label: &str,
    value: &str,
    browse_label: &str,
    action: StudioAction,
    actions: &mut Vec<StudioAction>,
) {
    ui.horizontal(|ui| {
        ui.label(
            RichText::new(label)
                .size(FONT_SIZE_SMALL)
                .strong()
                .color(TEXT_SECONDARY),
        );
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            if ui.add(secondary_button(browse_label)).clicked() {
                actions.push(action);
            }
        });
    });
    ui.add(
        egui::Label::new(
            RichText::new(value)
                .monospace()
                .size(10.5)
                .color(TEXT_MUTED),
        )
        .truncate(),
    )
    .on_hover_text(value);
    ui.add_space(2.0);
}

fn draw_export_conflicts_card(
    ui: &mut Ui,
    wb: &mut WorkbenchState,
    actions: &mut Vec<StudioAction>,
) {
    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        ui.horizontal(|ui| {
            draw_section_header(ui, wb.tr(TrKey::UiTabDiagnosticsConflicts));
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                if ui
                    .add_enabled(
                        wb.loaded_scene.is_some() && !wb.is_busy,
                        secondary_button(wb.tr(TrKey::UiDiagScanConflictsBtn)),
                    )
                    .clicked()
                {
                    actions.push(StudioAction::RunPreflightAndConflictScan);
                }
            });
        });

        if let Some(report) = wb.preflight_report.as_ref() {
            ui.add(
                egui::Label::new(
                    RichText::new(&report.headline)
                        .size(FONT_SIZE_SMALL)
                        .strong()
                        .color(if report.error_count() > 0 {
                            STATUS_ERROR
                        } else if report.warning_count() > 0 {
                            STATUS_WARN
                        } else {
                            STATUS_OK
                        }),
                )
                .wrap(),
            );

            Frame::none()
                .fill(EXTREME_BG)
                .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
                .rounding(Rounding::same(STUDIO_ROUNDING))
                .inner_margin(Margin::symmetric(7.0, 5.0))
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.spacing_mut().item_spacing = Vec2::new(5.0, 4.0);

                    for item in &report.items {
                        let (badge, color) = match item.severity {
                            AvatarDiagnosticSeverity::Pass => {
                                (wb.tr(TrKey::EnvStatusPass), STATUS_OK)
                            }
                            AvatarDiagnosticSeverity::Warning => {
                                (wb.tr(TrKey::EnvStatusWarn), STATUS_WARN)
                            }
                            AvatarDiagnosticSeverity::Error => {
                                (wb.tr(TrKey::EnvStatusFail), STATUS_ERROR)
                            }
                        };
                        ui.horizontal_wrapped(|ui| {
                            status_pill(ui, badge, color);
                            ui.label(
                                RichText::new(&item.title)
                                    .size(FONT_SIZE_SMALL)
                                    .strong()
                                    .color(TEXT_PRIMARY),
                            );
                            ui.label(
                                RichText::new(&item.explanation)
                                    .size(FONT_SIZE_SMALL)
                                    .color(TEXT_SECONDARY),
                            );
                            if !item.fix_suggestion.is_empty()
                                && item.severity != AvatarDiagnosticSeverity::Pass
                            {
                                ui.label(
                                    RichText::new(format!("→ {}", item.fix_suggestion))
                                        .size(FONT_SIZE_SMALL)
                                        .color(STATUS_WARN),
                                );
                            }
                        });
                    }
                });

            if !wb.addon_conflicts.is_empty() {
                ui.label(
                    RichText::new(wb.tr(TrKey::PanelAddonConflicts))
                        .size(FONT_SIZE_SMALL)
                        .strong()
                        .color(STATUS_WARN),
                );
                for conflict in &wb.addon_conflicts {
                    ui.horizontal_wrapped(|ui| {
                        status_pill(ui, wb.tr(TrKey::EnvStatusWarn), STATUS_WARN);
                        ui.label(
                            RichText::new(&conflict.relative_key)
                                .size(FONT_SIZE_SMALL)
                                .strong()
                                .color(TEXT_PRIMARY),
                        );
                        ui.label(
                            RichText::new(&conflict.conflicting_internal_path)
                                .size(FONT_SIZE_SMALL)
                                .color(TEXT_MUTED),
                        );
                    });
                }
            } else {
                ui.horizontal(|ui| {
                    status_pill(ui, wb.tr(TrKey::EnvStatusPass), STATUS_OK);
                    ui.label(
                        RichText::new(wb.tr(TrKey::UiExportConflictsClean))
                            .size(FONT_SIZE_SMALL)
                            .color(STATUS_OK),
                    );
                });
            }
        } else {
            ui.add(
                egui::Label::new(
                    RichText::new(wb.tr(TrKey::UiDiagEmptyHint))
                        .size(FONT_SIZE_SMALL)
                        .color(TEXT_MUTED),
                )
                .wrap(),
            );
        }
    });
}

fn draw_export_build_log_card(ui: &mut Ui, wb: &mut WorkbenchState) {
    let log_title = format!("{} ({})", wb.tr(TrKey::UiTabBuildLog), wb.build_log.len());

    card_frame().show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);

        egui::CollapsingHeader::new(
            RichText::new(log_title)
                .size(FONT_SIZE_SMALL)
                .strong()
                .color(TEXT_PRIMARY),
        )
        .id_salt("manikin_export_build_log_collapse")
        .default_open(!wb.build_log.is_empty() || wb.is_busy)
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if ui
                        .add(secondary_button(wb.tr(TrKey::UiLogClearBtn)))
                        .clicked()
                    {
                        wb.build_log.clear();
                    }
                    if ui
                        .add_enabled(
                            !wb.build_log.is_empty(),
                            secondary_button(wb.tr(TrKey::UiLogCopyBtn)),
                        )
                        .clicked()
                    {
                        ui.ctx().copy_text(wb.build_log.join("\n"));
                    }
                });
            });

            Frame::none()
                .fill(EXTREME_BG)
                .stroke(Stroke::new(1.0_f32, STROKE_HAIRLINE))
                .rounding(Rounding::same(STUDIO_ROUNDING))
                .inner_margin(Margin::same(6.0))
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ScrollArea::vertical()
                        .id_salt("manikin_export_build_log_scroll")
                        .max_height(180.0)
                        .stick_to_bottom(true)
                        .auto_shrink([false, true])
                        .show(ui, |ui| {
                            if wb.build_log.is_empty() {
                                ui.label(
                                    RichText::new(wb.tr(TrKey::UiLogEmptyHint))
                                        .monospace()
                                        .size(FONT_SIZE_SMALL)
                                        .color(TEXT_MUTED),
                                );
                            } else {
                                for line in &wb.build_log {
                                    ui.label(
                                        RichText::new(line)
                                            .monospace()
                                            .size(10.5)
                                            .color(TEXT_SECONDARY),
                                    );
                                }
                            }
                        });
                });
        });
    });
}

fn status_pill(ui: &mut Ui, label: &str, color: Color32) {
    Frame::none()
        .fill(CARD_FILL)
        .stroke(Stroke::new(1.0_f32, color))
        .rounding(Rounding::same(STUDIO_ROUNDING))
        .inner_margin(Margin::symmetric(5.0, 1.0))
        .show(ui, |ui| {
            ui.label(RichText::new(label).size(10.0).strong().color(color));
        });
}
