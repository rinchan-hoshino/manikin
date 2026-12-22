//! Native Rust headless CLI for Manikin (`manikin env`, `manikin inspect`, `manikin convert`).
//!
//! 100% flag-compatible with `src/Manikin.Cli/Program.cs`, extended with 4-language `--lang`
//! localization (`auto`, `en`, `zh-CN`, `zh-TW`, `ja`), `EnvironmentDoctor`, `AvatarDiagnosticsAnalyzer`,
//! `L4d2AddonConflictScanner`, `--skip-compile`, and 8-preset `--voice-preset` voice pack bundling.

use std::io::Write;
use std::path::{Path, PathBuf};

use manikin_core::audio::voice_catalog::VoicePresetCatalog;
use manikin_core::compiler::{AvatarInspectResult, ManikinConverter};
use manikin_core::diagnostics::{
    AvatarDiagnosticSeverity, DoctorStatus, EnvironmentDoctor, PreFlightDiagnosticsReport,
};
use manikin_core::models::{
    CompilerKind, ConvertOptions, PartExportMode, PortraitBackgroundPreset, SurvivorId,
    VguiPortraitSettings, VoicePresetId, VoiceSelection,
};
use manikin_i18n::{tr, tr_fmt, ResolvedLanguage, TrKey, UiLanguage};
use serde::Serialize;

/// Main testable CLI entrypoint. `args` should exclude `argv[0]`.
pub fn run_cli<I, S, WOut, WErr>(args: I, stdout: &mut WOut, stderr: &mut WErr) -> i32
where
    I: IntoIterator<Item = S>,
    S: AsRef<str>,
    WOut: Write,
    WErr: Write,
{
    let raw_args: Vec<String> = args.into_iter().map(|s| s.as_ref().to_owned()).collect();

    let (lang, filtered_args) = match extract_global_lang(&raw_args) {
        Ok(res) => res,
        Err(err) => {
            let fallback_lang = UiLanguage::Auto.resolve();
            let _ = writeln!(stderr, "{} {}", tr(fallback_lang, TrKey::CliErrorPrefix), err);
            return 1;
        }
    };

    if filtered_args.is_empty() || is_help_flag(&filtered_args[0]) {
        // Support `manikin help <subcommand>`
        if filtered_args.len() >= 2 && filtered_args[0].eq_ignore_ascii_case("help") {
            match filtered_args[1].trim().to_ascii_lowercase().as_str() {
                "env" | "environment" | "doctor" => {
                    let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliEnvUsage));
                    return 0;
                }
                "inspect" => {
                    let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliInspectUsage));
                    return 0;
                }
                "convert" => {
                    let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliConvertUsage));
                    return 0;
                }
                _ => {}
            }
        }
        print_usage(lang, stdout);
        return 0;
    }

    let command = filtered_args[0].trim().to_ascii_lowercase();
    let rest = &filtered_args[1..];

    let result = match command.as_str() {
        "env" | "environment" | "doctor" => run_env(lang, rest, stdout, stderr),
        "inspect" => run_inspect(lang, rest, stdout, stderr),
        "convert" => run_convert(lang, rest, stdout, stderr),
        _ => {
            let _ = writeln!(
                stderr,
                "{}",
                tr_fmt(lang, TrKey::CliUnknownCommand, &[("command", &command)])
            );
            print_usage(lang, stdout);
            Ok(1)
        }
    };

    match result {
        Ok(code) => code,
        Err(err) => {
            let _ = writeln!(stderr, "{} {}", tr(lang, TrKey::CliErrorPrefix), err);
            1
        }
    }
}

/// Extracts `--lang <val>` or `--lang=<val>` from anywhere in the argument list.
fn extract_global_lang(args: &[String]) -> Result<(ResolvedLanguage, Vec<String>), String> {
    let default_lang = UiLanguage::Auto.resolve();
    let mut selected: Option<UiLanguage> = None;
    let mut remaining = Vec::with_capacity(args.len());
    let mut i = 0;

    while i < args.len() {
        let arg = &args[i];
        if arg == "--lang" {
            if i + 1 >= args.len() {
                return Err(tr_fmt(
                    default_lang,
                    TrKey::CliMissingOptionValue,
                    &[("option", "--lang")],
                ));
            }
            let val = &args[i + 1];
            let parsed = UiLanguage::from_tag(val).ok_or_else(|| {
                tr_fmt(default_lang, TrKey::CliInvalidLanguage, &[("value", val)])
            })?;
            selected = Some(parsed);
            i += 2;
        } else if let Some(val) = arg.strip_prefix("--lang=") {
            let parsed = UiLanguage::from_tag(val).ok_or_else(|| {
                tr_fmt(default_lang, TrKey::CliInvalidLanguage, &[("value", val)])
            })?;
            selected = Some(parsed);
            i += 1;
        } else {
            remaining.push(arg.clone());
            i += 1;
        }
    }

    let resolved = selected.unwrap_or(UiLanguage::Auto).resolve();
    Ok((resolved, remaining))
}

fn is_help_flag(arg: &str) -> bool {
    matches!(arg, "-h" | "--help" | "help" | "/?")
}

fn print_usage<W: Write>(lang: ResolvedLanguage, out: &mut W) {
    let _ = writeln!(out, "{}", tr(lang, TrKey::CliUsageHeader));
    let _ = writeln!(out, "{}", tr(lang, TrKey::CliUsageTitle));
    let _ = writeln!(out, "{}", tr(lang, TrKey::CliUsageEnvLine));
    let _ = writeln!(out, "{}", tr(lang, TrKey::CliUsageInspectLine));
    let _ = writeln!(out, "{}", tr(lang, TrKey::CliUsageConvertLine));
    let _ = writeln!(out);
    let _ = writeln!(out, "{}", tr(lang, TrKey::CliUsageGlobalLangHint));
    let _ = writeln!(out, "{}", tr(lang, TrKey::CliUsageConvertHelpHint));
}

fn next_value<'a>(
    lang: ResolvedLanguage,
    args: &'a [String],
    idx: &mut usize,
    flag: &str,
) -> Result<&'a str, String> {
    if *idx + 1 >= args.len() {
        return Err(tr_fmt(
            lang,
            TrKey::CliMissingOptionValue,
            &[("option", flag)],
        ));
    }
    *idx += 1;
    Ok(args[*idx].as_str())
}

fn parse_f32(lang: ResolvedLanguage, raw: &str, flag: &str) -> Result<f32, String> {
    raw.trim().parse::<f32>().map_err(|_| {
        tr_fmt(
            lang,
            TrKey::CliInvalidNumber,
            &[("value", raw), ("option", flag)],
        )
    })
}

fn parse_u32(lang: ResolvedLanguage, raw: &str, flag: &str) -> Result<u32, String> {
    raw.trim().parse::<u32>().map_err(|_| {
        tr_fmt(
            lang,
            TrKey::CliInvalidNumber,
            &[("value", raw), ("option", flag)],
        )
    })
}

fn parse_survivor(lang: ResolvedLanguage, raw: &str) -> Result<SurvivorId, String> {
    SurvivorId::from_name_or_codename(raw)
        .ok_or_else(|| tr_fmt(lang, TrKey::CliInvalidSurvivor, &[("value", raw)]))
}

fn parse_voice_preset(lang: ResolvedLanguage, raw: &str) -> Result<VoicePresetId, String> {
    VoicePresetId::from_id(raw)
        .ok_or_else(|| tr_fmt(lang, TrKey::CliInvalidVoicePreset, &[("value", raw)]))
}

fn apply_height_mode(
    lang: ResolvedLanguage,
    options: &mut ConvertOptions,
    raw: &str,
) -> Result<(), String> {
    match raw.trim().to_ascii_lowercase().as_str() {
        "reference" | "ref" => {
            options.match_reference_height = true;
            options.uniform_median_survivor_height = false;
            Ok(())
        }
        "median" | "uniform" | "uniform-median" => {
            options.match_reference_height = true;
            options.uniform_median_survivor_height = true;
            Ok(())
        }
        "scale" | "manual" => {
            options.match_reference_height = false;
            options.uniform_median_survivor_height = false;
            Ok(())
        }
        _ => Err(tr_fmt(
            lang,
            TrKey::CliInvalidHeightMode,
            &[("value", raw)],
        )),
    }
}

fn apply_portrait_bg(
    lang: ResolvedLanguage,
    options: &mut ConvertOptions,
    raw: &str,
) -> Result<(), String> {
    let trimmed = raw.trim();
    if trimmed.starts_with('#') {
        if VguiPortraitSettings::try_parse_hex_rgb(Some(trimmed)).is_some() {
            options.portrait_settings.background_preset = PortraitBackgroundPreset::SolidColor;
            options.portrait_settings.custom_background_hex =
                VguiPortraitSettings::normalize_hex_color(Some(trimmed), "#1E293B");
            return Ok(());
        }
        return Err(tr_fmt(
            lang,
            TrKey::CliInvalidPortraitBg,
            &[("value", raw)],
        ));
    }

    match trimmed.to_ascii_lowercase().as_str() {
        "cold-steel" | "cold_steel" | "survival-cold-steel" | "survival_cold_steel" => {
            options.portrait_settings.background_preset =
                PortraitBackgroundPreset::SurvivalColdSteel;
            Ok(())
        }
        "warm-amber" | "warm_amber" | "warm-amber-backlight" | "warm_amber_backlight" => {
            options.portrait_settings.background_preset =
                PortraitBackgroundPreset::WarmAmberBacklight;
            Ok(())
        }
        "deep-teal" | "deep_teal" | "deep-teal-night-fog" | "deep_teal_night_fog" => {
            options.portrait_settings.background_preset =
                PortraitBackgroundPreset::DeepTealNightFog;
            Ok(())
        }
        "crimson" | "crimson-alert" | "crimson_alert" => {
            options.portrait_settings.background_preset = PortraitBackgroundPreset::CrimsonAlert;
            Ok(())
        }
        "solid" | "solid-color" | "solid_color" => {
            options.portrait_settings.background_preset = PortraitBackgroundPreset::SolidColor;
            Ok(())
        }
        "transparent" | "none" => {
            options.portrait_settings.background_preset = PortraitBackgroundPreset::Transparent;
            Ok(())
        }
        _ => Err(tr_fmt(
            lang,
            TrKey::CliInvalidPortraitBg,
            &[("value", raw)],
        )),
    }
}

fn apply_compiler_option(options: &mut ConvertOptions, raw: &str) {
    match raw.trim().to_ascii_lowercase().as_str() {
        "auto" => options.preferred_compiler = CompilerKind::Auto,
        "studiomdl" => options.preferred_compiler = CompilerKind::StudioMdl,
        "nekomdl" => options.preferred_compiler = CompilerKind::NekoMdl,
        _ => options.custom_compiler_path = Some(raw.to_owned()),
    }
}

fn apply_part_list(options: &mut ConvertOptions, comma_list: &str, mode: PartExportMode) {
    for item in comma_list.split(',').map(str::trim).filter(|s| !s.is_empty()) {
        options.part_modes.insert(item.to_owned(), mode);
    }
}

fn doctor_badge(lang: ResolvedLanguage, status: DoctorStatus) -> &'static str {
    match status {
        DoctorStatus::Pass => tr(lang, TrKey::CliBadgeOk),
        DoctorStatus::Warning => tr(lang, TrKey::CliBadgeWarn),
        DoctorStatus::Error => tr(lang, TrKey::CliBadgeFail),
    }
}

fn diag_badge(lang: ResolvedLanguage, severity: AvatarDiagnosticSeverity) -> &'static str {
    match severity {
        AvatarDiagnosticSeverity::Pass => tr(lang, TrKey::CliBadgeOk),
        AvatarDiagnosticSeverity::Warning => tr(lang, TrKey::CliBadgeWarn),
        AvatarDiagnosticSeverity::Error => tr(lang, TrKey::CliBadgeFail),
    }
}

fn localize_source_format<'a>(lang: ResolvedLanguage, raw: &'a str) -> &'a str {
    match raw {
        "VRCSDK 角色预处理" => match lang {
            ResolvedLanguage::En => "VRCSDK Preprocessed",
            ResolvedLanguage::ZhCn => "VRCSDK 角色预处理",
            ResolvedLanguage::ZhTw => "VRCSDK 角色預處理",
            ResolvedLanguage::Ja => "VRCSDK プリプロセス済み",
        },
        "Unity 已烘焙" => match lang {
            ResolvedLanguage::En => "Unity Baked",
            ResolvedLanguage::ZhCn => "Unity 已烘焙",
            ResolvedLanguage::ZhTw => "Unity 已烘焙",
            ResolvedLanguage::Ja => "Unity ベイク済み",
        },
        other => other,
    }
}

fn voice_preset_localized_name(lang: ResolvedLanguage, preset: VoicePresetId) -> &'static str {
    let key = match preset {
        VoicePresetId::None => TrKey::VoicePresetNoneName,
        VoicePresetId::SoftLoli => TrKey::VoicePresetSoftLoliName,
        VoicePresetId::GenkiGirl => TrKey::VoicePresetGenkiGirlName,
        VoicePresetId::CoolGirl => TrKey::VoicePresetCoolGirlName,
        VoicePresetId::MatureSister => TrKey::VoicePresetMatureSisterName,
        VoicePresetId::BrightBoy => TrKey::VoicePresetBrightBoyName,
        VoicePresetId::FreshYouth => TrKey::VoicePresetFreshYouthName,
        VoicePresetId::CalmMale => TrKey::VoicePresetCalmMaleName,
        VoicePresetId::NeutralVoice => TrKey::VoicePresetNeutralVoiceName,
    };
    tr(lang, key)
}

// ============================================================================
// Subcommand: `manikin env` (`environment`, `doctor`)
// ============================================================================

fn run_env<WOut: Write, WErr: Write>(
    lang: ResolvedLanguage,
    args: &[String],
    stdout: &mut WOut,
    _stderr: &mut WErr,
) -> Result<i32, String> {
    let mut custom_unity: Option<PathBuf> = None;
    let mut custom_l4d2: Option<PathBuf> = None;
    let mut custom_studiomdl: Option<PathBuf> = None;
    let mut custom_nekomdl: Option<PathBuf> = None;
    let mut unity_project: Option<PathBuf> = None;
    let mut json_output = false;

    let mut i = 0;
    while i < args.len() {
        let arg = args[i].as_str();
        if is_help_flag(arg) {
            let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliEnvUsage));
            return Ok(0);
        }
        match arg {
            "--unity" => {
                custom_unity = Some(PathBuf::from(next_value(lang, args, &mut i, arg)?));
            }
            "--l4d2" | "--l4d2-root" => {
                custom_l4d2 = Some(PathBuf::from(next_value(lang, args, &mut i, arg)?));
            }
            "--studiomdl" => {
                custom_studiomdl = Some(PathBuf::from(next_value(lang, args, &mut i, arg)?));
            }
            "--nekomdl" => {
                custom_nekomdl = Some(PathBuf::from(next_value(lang, args, &mut i, arg)?));
            }
            "--project" => {
                unity_project = Some(PathBuf::from(next_value(lang, args, &mut i, arg)?));
            }
            "--json" => {
                json_output = true;
            }
            _ => {
                return Err(tr_fmt(lang, TrKey::CliUnknownOption, &[("option", arg)]));
            }
        }
        i += 1;
    }

    let compiler_override = custom_nekomdl.as_deref().or(custom_studiomdl.as_deref());
    let mut report = EnvironmentDoctor::diagnose(
        lang,
        unity_project.as_deref(),
        custom_unity.as_deref(),
        custom_l4d2.as_deref(),
        compiler_override,
        true,
    );

    if let Some(ref studio_path) = custom_studiomdl {
        if studio_path.is_file() {
            report.l4d2_env.studio_mdl_path = Some(studio_path.display().to_string());
        }
    }

    let compile_ready = report.is_ready_to_convert() || report.l4d2_env.can_compile();

    if json_output {
        let json = serde_json::to_string_pretty(&report).map_err(|e| e.to_string())?;
        let _ = writeln!(stdout, "{json}");
        return Ok(if compile_ready { 0 } else { 2 });
    }

    let not_found = tr(lang, TrKey::CliValueNotFound);
    let none_label = tr(lang, TrKey::CliValueNone);
    let env = &report.l4d2_env;
    let libs = if env.steam_library_paths.is_empty() {
        none_label.to_owned()
    } else {
        env.steam_library_paths.join(", ")
    };

    let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliEnvHeader));
    let _ = writeln!(
        stdout,
        "  {:<16}: {}",
        tr(lang, TrKey::CliEnvSteamRoot),
        env.steam_root_path.as_deref().unwrap_or(not_found)
    );
    let _ = writeln!(
        stdout,
        "  {:<16}: {}",
        tr(lang, TrKey::CliEnvSteamLibraries),
        libs
    );
    let _ = writeln!(
        stdout,
        "  {:<16}: {}",
        tr(lang, TrKey::CliEnvL4d2Root),
        env.l4d2_root_path.as_deref().unwrap_or(not_found)
    );
    let _ = writeln!(
        stdout,
        "  {:<16}: {}",
        tr(lang, TrKey::CliEnvL4d2Addons),
        env.addons_dir.as_deref().unwrap_or(not_found)
    );
    let _ = writeln!(
        stdout,
        "  {:<16}: {}",
        tr(lang, TrKey::CliEnvStudioMdl),
        env.studio_mdl_path.as_deref().unwrap_or(not_found)
    );
    let _ = writeln!(
        stdout,
        "  {:<16}: {}",
        tr(lang, TrKey::CliEnvVpkExe),
        env.vpk_exe_path.as_deref().unwrap_or(not_found)
    );
    let _ = writeln!(
        stdout,
        "  {:<16}: {}",
        tr(lang, TrKey::CliEnvNekoMdl),
        env.neko_mdl_path.as_deref().unwrap_or(not_found)
    );
    let _ = writeln!(
        stdout,
        "  {:<16}: {}",
        tr(lang, TrKey::CliEnvCompileReady),
        if compile_ready {
            tr(lang, TrKey::CliValueYes)
        } else {
            tr(lang, TrKey::CliValueNo)
        }
    );

    let _ = writeln!(stdout);
    let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliEnvDoctorChecksHeader));
    let _ = writeln!(stdout, "  {}", report.headline);
    for check in &report.checks {
        let badge = doctor_badge(lang, check.status);
        let _ = writeln!(stdout, "  [{badge}] {}: {}", check.title, check.summary);
        if let Some(ref p) = check.detected_path {
            if !p.trim().is_empty() {
                let _ = writeln!(stdout, "       {}: {}", tr(lang, TrKey::CliEnvPathLabel), p);
            }
        }
        if !check.detail.trim().is_empty() {
            let _ = writeln!(
                stdout,
                "       {}: {}",
                tr(lang, TrKey::CliEnvDetailLabel),
                check.detail
            );
        }
    }

    Ok(if compile_ready { 0 } else { 2 })
}

// ============================================================================
// Subcommand: `manikin inspect <input>`
// ============================================================================

#[derive(Serialize)]
struct InspectJsonOutput {
    inspect: AvatarInspectResult,
    blendshape_count: usize,
    phys_bone_chain_count: usize,
    diagnostics: PreFlightDiagnosticsReport,
}

fn run_inspect<WOut: Write, WErr: Write>(
    lang: ResolvedLanguage,
    args: &[String],
    stdout: &mut WOut,
    _stderr: &mut WErr,
) -> Result<i32, String> {
    if args.is_empty() || is_help_flag(&args[0]) {
        let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliInspectUsage));
        return Ok(if args.is_empty() { 1 } else { 0 });
    }

    let mut input_path: Option<PathBuf> = None;
    let mut entry_id: Option<String> = None;
    let mut custom_unity: Option<PathBuf> = None;
    let mut custom_l4d2: Option<String> = None;
    let mut diag_options = ConvertOptions::default();
    let mut json_output = false;

    let mut i = 0;
    while i < args.len() {
        let arg = args[i].as_str();
        if is_help_flag(arg) {
            let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliInspectUsage));
            return Ok(0);
        }
        match arg {
            "--input" | "-i" => {
                input_path = Some(PathBuf::from(next_value(lang, args, &mut i, arg)?));
            }
            "--entry" | "-e" | "--avatar" => {
                entry_id = Some(next_value(lang, args, &mut i, arg)?.to_owned());
            }
            "--unity" => {
                custom_unity = Some(PathBuf::from(next_value(lang, args, &mut i, arg)?));
            }
            "--l4d2" | "--l4d2-root" => {
                custom_l4d2 = Some(next_value(lang, args, &mut i, arg)?.to_owned());
            }
            "--height-mode" => {
                let val = next_value(lang, args, &mut i, arg)?;
                apply_height_mode(lang, &mut diag_options, val)?;
            }
            "--scale" | "--height-scale" => {
                let val = next_value(lang, args, &mut i, arg)?;
                diag_options.height_scale = parse_f32(lang, val, arg)?;
            }
            "--survivor" | "-s" => {
                let val = next_value(lang, args, &mut i, arg)?;
                diag_options.target_survivor = parse_survivor(lang, val)?;
            }
            "--json" => {
                json_output = true;
            }
            _ if !arg.starts_with('-') && input_path.is_none() => {
                input_path = Some(PathBuf::from(arg));
            }
            _ => {
                return Err(tr_fmt(lang, TrKey::CliUnknownOption, &[("option", arg)]));
            }
        }
        i += 1;
    }

    let input_path = input_path.ok_or_else(|| tr(lang, TrKey::CliMissingInputPath).to_owned())?;

    let converter = ManikinConverter::with_language(lang);
    let scene = converter.load_scene(
        &input_path,
        entry_id.as_deref(),
        custom_unity.as_deref(),
        false,
    )?;
    let info = converter.inspect_scene(&scene);
    let blendshape_count: usize = scene.mesh_parts.iter().map(|p| p.blend_shapes.len()).sum();
    let phys_bone_count = scene
        .phys_bones
        .len()
        .max(info.spring_bone_count);

    let env = converter.detect_environment(custom_l4d2.as_deref(), None);
    let addons_dir = env
        .addons_dir
        .as_deref()
        .map(Path::new)
        .filter(|p| p.is_dir());
    let preflight =
        converter.preflight_diagnostics(&scene, None, &diag_options, addons_dir, None);

    if json_output {
        let payload = InspectJsonOutput {
            inspect: info,
            blendshape_count,
            phys_bone_chain_count: phys_bone_count,
            diagnostics: preflight,
        };
        let json = serde_json::to_string_pretty(&payload).map_err(|e| e.to_string())?;
        let _ = writeln!(stdout, "{json}");
        return Ok(0);
    }

    let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliInspectHeader));
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliInspectAvatar),
        info.avatar_name
    );
    let display_format = localize_source_format(lang, &info.source_format);
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliInspectFormat),
        display_format
    );
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliInspectSource),
        info.source_path
    );
    if let Some(ref sel) = info.selected_entry_id {
        if !sel.trim().is_empty() {
            let _ = writeln!(
                stdout,
                "{:<16}: {}",
                tr(lang, TrKey::CliInspectSelectedEntry),
                sel
            );
        }
    }

    let rate = format!("{:.1}", info.core_bone_match_rate() * 100.0);
    let total_bones_s = info.total_bones.to_string();
    let humanoid_s = info.matched_humanoid_bones.to_string();
    let core_s = info.matched_core_humanoid_bones.to_string();
    let req_s = info.required_core_humanoid_bones.to_string();
    let spring_s = phys_bone_count.to_string();
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliInspectBones),
        tr_fmt(
            lang,
            TrKey::CliInspectBonesSummary,
            &[
                ("total", &total_bones_s),
                ("humanoid", &humanoid_s),
                ("core", &core_s),
                ("req", &req_s),
                ("rate", &rate),
                ("spring", &spring_s),
            ],
        )
    );

    let tris_s = info.total_triangles.to_string();
    let verts_s = info.total_vertices.to_string();
    let parts_s = info.parts.len().to_string();
    let bs_s = blendshape_count.to_string();
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliInspectGeometry),
        tr_fmt(
            lang,
            TrKey::CliInspectGeometrySummary,
            &[
                ("tris", &tris_s),
                ("verts", &verts_s),
                ("parts", &parts_s),
                ("blendshapes", &bs_s),
            ],
        )
    );

    let mat_total_s = info.materials.len().to_string();
    let mat_tex_s = info.embedded_texture_count.to_string();
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliInspectMaterials),
        tr_fmt(
            lang,
            TrKey::CliInspectMaterialsSummary,
            &[("total", &mat_total_s), ("textured", &mat_tex_s)],
        )
    );

    if !info.available_entries.is_empty() {
        let count_s = info.available_entries.len().to_string();
        let _ = writeln!(stdout);
        let _ = writeln!(
            stdout,
            "{}",
            tr_fmt(lang, TrKey::CliInspectPackageEntries, &[("count", &count_s)])
        );
        for (idx, entry) in info.available_entries.iter().enumerate() {
            let selected = info
                .selected_entry_id
                .as_deref()
                .is_some_and(|s| s.eq_ignore_ascii_case(&entry.id));
            let mark = if selected { "*" } else { " " };
            let _ = writeln!(
                stdout,
                "  {mark} [{idx}] {} | kind={} | score={} | id={} | path={}",
                entry.display_name, entry.kind, entry.score, entry.id, entry.asset_path
            );
        }
    }

    let _ = writeln!(stdout);
    let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliInspectMeshParts));
    let none_label = tr(lang, TrKey::CliValueNone);
    for p in &info.parts {
        let mats = if p.material_names.is_empty() {
            none_label.to_owned()
        } else {
            p.material_names.join(", ")
        };
        let _ = writeln!(
            stdout,
            "  - {} | mode={:?} | tris={} | verts={} | materials=[{}]",
            p.name, p.recommended_mode, p.triangle_count, p.vertex_count, mats
        );
    }

    if !info.materials.is_empty() {
        let _ = writeln!(stdout);
        let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliInspectMaterialsList));
        for m in &info.materials {
            let tex_status = if m.has_texture {
                format!("{} ({})", tr(lang, TrKey::CliBadgeOk), m.texture_name)
            } else {
                format!("{} ({})", tr(lang, TrKey::CliBadgeFail), m.texture_name)
            };
            let _ = writeln!(
                stdout,
                "  - [{}] {} | tex={} | alphaTest={}",
                m.index, m.name, tex_status, m.force_alpha_test
            );
        }
    }

    if !info.diagnostics.is_empty() {
        let _ = writeln!(stdout);
        let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliInspectSceneDiagnostics));
        for d in &info.diagnostics {
            let _ = writeln!(stdout, "  * {d}");
        }
    }

    let _ = writeln!(stdout);
    let _ = writeln!(
        stdout,
        "{}",
        tr_fmt(
            lang,
            TrKey::CliInspectPreflightHeader,
            &[("survivor", preflight.target_survivor.display_name())],
        )
    );
    let err_s = preflight.error_count().to_string();
    let warn_s = preflight.warning_count().to_string();
    let pass_s = preflight.pass_count().to_string();
    let _ = writeln!(
        stdout,
        "  {}",
        tr_fmt(
            lang,
            TrKey::CliInspectPreflightCounts,
            &[
                ("headline", &preflight.headline),
                ("errors", &err_s),
                ("warnings", &warn_s),
                ("pass", &pass_s),
            ],
        )
    );
    for item in &preflight.items {
        let badge = diag_badge(lang, item.severity);
        let _ = writeln!(stdout, "  [{badge}] ({}) {}", item.code, item.title);
        if !item.explanation.trim().is_empty() {
            let _ = writeln!(stdout, "       {}", item.explanation);
        }
        if !item.fix_suggestion.trim().is_empty() {
            let _ = writeln!(
                stdout,
                "       {}: {}",
                tr(lang, TrKey::CliInspectFixLabel),
                item.fix_suggestion
            );
        }
    }

    if !preflight.addon_conflicts.is_empty() {
        let count_s = preflight.addon_conflicts.len().to_string();
        let _ = writeln!(stdout);
        let _ = writeln!(
            stdout,
            "{}",
            tr_fmt(
                lang,
                TrKey::CliInspectAddonConflictsHeader,
                &[("count", &count_s)],
            )
        );
        for c in &preflight.addon_conflicts {
            let _ = writeln!(
                stdout,
                "  - [{}] {:?} ({})",
                c.relative_key, c.conflict_kind, c.conflicting_internal_path
            );
        }
    }

    Ok(0)
}

// ============================================================================
// Subcommand: `manikin convert <input>`
// ============================================================================

fn run_convert<WOut: Write, WErr: Write>(
    lang: ResolvedLanguage,
    args: &[String],
    stdout: &mut WOut,
    stderr: &mut WErr,
) -> Result<i32, String> {
    if args.is_empty() || is_help_flag(&args[0]) {
        let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliConvertUsage));
        return Ok(if args.is_empty() { 1 } else { 0 });
    }

    let mut input_path: Option<PathBuf> = None;
    let mut output_vpk: Option<String> = None;
    let mut entry_id: Option<String> = None;
    let mut custom_unity: Option<PathBuf> = None;
    let mut voice_pack_dir: Option<PathBuf> = None;
    let mut voice_preset_specified = false;
    let mut custom_voice_dir_specified = false;
    let mut convert_all_survivors = false;
    let mut install_to_addons = false;
    let mut addon_version: Option<String> = None;
    let mut options = ConvertOptions::default();

    let mut i = 0;
    while i < args.len() {
        let arg = args[i].as_str();
        if is_help_flag(arg) {
            let _ = writeln!(stdout, "{}", tr(lang, TrKey::CliConvertUsage));
            return Ok(0);
        }
        if !arg.starts_with('-') && input_path.is_none() {
            input_path = Some(PathBuf::from(arg));
            i += 1;
            continue;
        }

        match arg {
            "--input" | "-i" => {
                input_path = Some(PathBuf::from(next_value(lang, args, &mut i, arg)?));
            }
            "--entry" | "-e" | "--avatar" => {
                entry_id = Some(next_value(lang, args, &mut i, arg)?.to_owned());
            }
            "--survivor" | "-s" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                if raw.trim().eq_ignore_ascii_case("all") {
                    convert_all_survivors = true;
                } else {
                    convert_all_survivors = false;
                    options.target_survivor = parse_survivor(lang, raw)?;
                }
            }
            "--out" | "--output" | "-o" => {
                output_vpk = Some(next_value(lang, args, &mut i, arg)?.to_owned());
            }
            "--compiler" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                apply_compiler_option(&mut options, raw);
            }
            "--voice-preset" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                let preset = parse_voice_preset(lang, raw)?;
                if custom_voice_dir_specified && preset != VoicePresetId::None {
                    return Err(tr(lang, TrKey::CliErrVoiceConflict).to_owned());
                }
                if preset != VoicePresetId::None {
                    voice_preset_specified = true;
                }
                options.set_voice_selection(VoiceSelection::Preset(preset));
                options.embed_voice_in_vpk = preset != VoicePresetId::None;
            }
            "--custom-voice-dir" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                if voice_preset_specified {
                    return Err(tr(lang, TrKey::CliErrVoiceConflict).to_owned());
                }
                custom_voice_dir_specified = true;
                options.set_voice_selection(VoiceSelection::CustomFolder(PathBuf::from(raw)));
                options.embed_voice_in_vpk = true;
            }
            "--voice-pack-dir" => {
                voice_pack_dir = Some(PathBuf::from(next_value(lang, args, &mut i, arg)?));
            }
            "--voice-cache-dir" => {
                options.voice_cache_dir_override =
                    Some(next_value(lang, args, &mut i, arg)?.to_owned());
            }
            "--voice-pack-zip" => {
                options.voice_pack_zip_override =
                    Some(next_value(lang, args, &mut i, arg)?.to_owned());
            }
            "--no-verify-voice-hash" => {
                options.verify_voice_pack_hash = false;
            }
            "--l4n-parts" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                apply_part_list(&mut options, raw, PartExportMode::BodygroupToggle);
            }
            "--hide-parts" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                apply_part_list(&mut options, raw, PartExportMode::Hidden);
            }
            "--height-mode" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                apply_height_mode(lang, &mut options, raw)?;
            }
            "--height-offset" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                options.ground_offset_inches = parse_f32(lang, raw, arg)?;
            }
            "--height-scale" | "--scale" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                options.height_scale = parse_f32(lang, raw, arg)?;
            }
            "--uniform-median-height" => {
                options.uniform_median_survivor_height = true;
            }
            "--arm-adduction" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                options.arm_fold_angle_deg = parse_f32(lang, raw, arg)?;
            }
            "--jiggle-cone" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                options.jiggle_cone_angle_deg = parse_f32(lang, raw, arg)?;
                if options.jiggle_cone_angle_deg <= 0.0 {
                    options.enable_jiggle_bones = false;
                }
            }
            "--outline-width" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                let width = parse_f32(lang, raw, arg)?;
                options.outline_width_inches = width;
                options.enable_outline = width > 0.0;
            }
            "--unity" => {
                custom_unity = Some(PathBuf::from(next_value(lang, args, &mut i, arg)?));
            }
            "--l4d2-root" | "--l4d2" => {
                options.custom_l4d2_root_path =
                    Some(next_value(lang, args, &mut i, arg)?.to_owned());
            }
            "--studiomdl" => {
                let raw = next_value(lang, args, &mut i, arg)?.to_owned();
                options.preferred_compiler = CompilerKind::StudioMdl;
                options.custom_compiler_path = Some(raw);
            }
            "--nekomdl" => {
                options.custom_nekomdl_path = Some(next_value(lang, args, &mut i, arg)?.to_owned());
            }
            "--title" | "--addon-title" => {
                options.addon_title = next_value(lang, args, &mut i, arg)?.to_owned();
            }
            "--author" | "--addon-author" => {
                options.addon_author = next_value(lang, args, &mut i, arg)?.to_owned();
            }
            "--addon-version" => {
                addon_version = Some(next_value(lang, args, &mut i, arg)?.to_owned());
            }
            "--addon-description" | "--description" => {
                options.addon_description = next_value(lang, args, &mut i, arg)?.to_owned();
            }
            "--namespace" => {
                options.model_namespace = next_value(lang, args, &mut i, arg)?.to_owned();
            }
            "--portrait" => {
                options.custom_vgui_portrait_path =
                    Some(next_value(lang, args, &mut i, arg)?.to_owned());
            }
            "--portrait-bg" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                apply_portrait_bg(lang, &mut options, raw)?;
            }
            "--max-tex" => {
                let raw = next_value(lang, args, &mut i, arg)?;
                options.max_texture_size = parse_u32(lang, raw, arg)?;
            }
            "--export-arms" => {
                options.generate_first_person_arms = true;
            }
            "--no-v-arms" | "--no-arms" => {
                options.generate_first_person_arms = false;
            }
            "--cull-hidden-body" | "--keep-hidden-body" => {
                // Accepted for CLI compatibility; occluded inner body culling is governed by retarget pipeline.
            }
            "--no-compress" => {
                options.compress_textures = false;
            }
            "--skip-compile" => {
                options.skip_compile = true;
                options.keep_working_directory = true;
            }
            "--install" => {
                install_to_addons = true;
            }
            "--keep-work" => {
                options.keep_working_directory = true;
            }
            "--work-dir" => {
                options.working_directory_override =
                    Some(next_value(lang, args, &mut i, arg)?.to_owned());
                options.keep_working_directory = true;
            }
            _ => {
                return Err(tr_fmt(lang, TrKey::CliUnknownOption, &[("option", arg)]));
            }
        }
        i += 1;
    }

    let input_path = input_path.ok_or_else(|| tr(lang, TrKey::CliMissingInputPath).to_owned())?;

    if let Some(ver) = addon_version.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
        if !options.addon_description.contains(ver) {
            if options.addon_description.is_empty() {
                options.addon_description = format!("v{ver}");
            } else {
                options.addon_description = format!("{} (v{ver})", options.addon_description);
            }
        }
    }

    // Resolve `--voice-pack-dir` smartly for both flat release-assets directories and standard VoiceCache layouts.
    if let Some(ref pack_dir) = voice_pack_dir {
        if pack_dir.is_file() {
            options.voice_pack_zip_override = Some(pack_dir.display().to_string());
        } else if !convert_all_survivors && options.voice_preset_id != VoicePresetId::None {
            let catalog = VoicePresetCatalog::embedded_catalog();
            if let Some(entry) =
                VoicePresetCatalog::find_pack(catalog, options.voice_preset_id, options.target_survivor)
            {
                let flat_zip = pack_dir.join(&entry.file_name);
                if flat_zip.is_file() {
                    options.voice_pack_zip_override = Some(flat_zip.display().to_string());
                } else {
                    options.voice_cache_dir_override = Some(pack_dir.display().to_string());
                }
            } else {
                options.voice_cache_dir_override = Some(pack_dir.display().to_string());
            }
        } else {
            options.voice_cache_dir_override = Some(pack_dir.display().to_string());
        }
    }

    let output_vpk = match output_vpk {
        Some(out) => out,
        None if options.skip_compile => {
            if let Some(ref wd) = options.working_directory_override {
                Path::new(wd)
                    .join(format!(
                        "{}.vpk",
                        options.target_survivor.display_name().to_ascii_lowercase()
                    ))
                    .display()
                    .to_string()
            } else {
                std::env::temp_dir()
                    .join(format!(
                        "manikin_dryrun_{}.vpk",
                        options.target_survivor.display_name().to_ascii_lowercase()
                    ))
                    .display()
                    .to_string()
            }
        }
        None => {
            return Err(tr(
                lang,
                if convert_all_survivors {
                    TrKey::CliMissingOutputDirPath
                } else {
                    TrKey::CliMissingOutputPath
                },
            )
            .to_owned());
        }
    };

    let converter = ManikinConverter::with_language(lang);
    let survivor_target_label = if convert_all_survivors {
        "all"
    } else {
        options.target_survivor.display_name()
    };
    let _ = writeln!(
        stdout,
        "{}",
        tr_fmt(
            lang,
            TrKey::CliConvertStarting,
            &[("survivor", survivor_target_label)],
        )
    );

    let scene = converter.load_scene(
        &input_path,
        entry_id.as_deref(),
        custom_unity.as_deref(),
        false,
    )?;

    if convert_all_survivors {
        let full_out = PathBuf::from(&output_vpk);
        let (out_dir, base_name) = if output_vpk.to_ascii_lowercase().ends_with(".vpk") {
            let dir = full_out
                .parent()
                .filter(|p| !p.as_os_str().is_empty())
                .map(Path::to_path_buf)
                .unwrap_or_else(|| PathBuf::from("."));
            let stem = full_out
                .file_stem()
                .and_then(|s| s.to_str())
                .map(str::to_owned);
            (dir, stem)
        } else {
            (full_out, None)
        };

        let mut progress_cb = |p: manikin_core::compiler::ConversionProgress| {
            let _ = writeln!(stdout, "[{:3}%] {}: {}", p.percent, p.stage, p.message);
        };
        let batch = converter.convert_all_survivors(
            &scene,
            &out_dir,
            base_name.as_deref(),
            &options,
            Some(&mut progress_cb),
            None,
        );

        let status_label = if batch.all_succeeded() {
            tr(lang, TrKey::CliLabelSuccess)
        } else {
            tr(lang, TrKey::CliLabelFailed)
        };
        let succ_s = batch.succeeded_count().to_string();
        let total_s = batch.reports.len().to_string();

        let _ = writeln!(stdout);
        let _ = writeln!(
            stdout,
            "{:<16}: {}",
            tr(lang, TrKey::CliLabelResult),
            tr_fmt(
                lang,
                TrKey::CliConvertBatchResultSummary,
                &[
                    ("status", status_label),
                    ("succeeded", &succ_s),
                    ("total", &total_s),
                ],
            )
        );
        let _ = writeln!(
            stdout,
            "{:<16}: {}",
            tr(lang, TrKey::CliConvertOutputDir),
            batch.output_directory
        );
        let _ = writeln!(
            stdout,
            "{:<16}: {}",
            tr(lang, TrKey::CliConvertBasePrefix),
            batch.base_file_name
        );
        if options.keep_working_directory {
            let _ = writeln!(
                stdout,
                "{:<16}: {}",
                tr(lang, TrKey::CliConvertWorkDir),
                batch.working_directory
            );
        }

        for r in &batch.reports {
            let badge = if r.success {
                tr(lang, TrKey::CliBadgeOk)
            } else {
                tr(lang, TrKey::CliBadgeFail)
            };
            let detail = if r.success {
                r.output_vpk_path.as_str()
            } else {
                r.errors
                    .first()
                    .map(String::as_str)
                    .unwrap_or(tr(lang, TrKey::CliConvertFailed))
            };
            let _ = writeln!(
                stdout,
                "  [{badge:<4}] {:<8} -> {detail}",
                r.target_survivor.display_name()
            );

            if install_to_addons && r.success && !r.skipped_compile {
                let installed = converter.install_vpk_to_addons(
                    Path::new(&r.output_vpk_path),
                    options.custom_l4d2_root_path.as_deref(),
                    true,
                )?;
                let _ = writeln!(
                    stdout,
                    "         {}: {}",
                    tr(lang, TrKey::CliConvertInstalledTo),
                    installed.display()
                );
            }
        }

        if !batch.warnings.is_empty() {
            let count_s = batch.warnings.len().to_string();
            let _ = writeln!(stdout);
            let _ = writeln!(
                stdout,
                "{}",
                tr_fmt(
                    lang,
                    TrKey::CliConvertSharedWarningsHeader,
                    &[("count", &count_s)],
                )
            );
            for w in &batch.warnings {
                let _ = writeln!(stdout, "  [{}] {w}", tr(lang, TrKey::CliBadgeWarn));
            }
        }

        if !batch.errors.is_empty() {
            let count_s = batch.errors.len().to_string();
            let _ = writeln!(stderr);
            let _ = writeln!(
                stderr,
                "{}",
                tr_fmt(lang, TrKey::CliConvertErrorsHeader, &[("count", &count_s)])
            );
            for e in &batch.errors {
                let _ = writeln!(stderr, "  [{}] {e}", tr(lang, TrKey::CliBadgeFail));
            }
        }

        return Ok(if batch.all_succeeded() { 0 } else { 1 });
    }

    let mut progress_cb = |p: manikin_core::compiler::ConversionProgress| {
        let _ = writeln!(stdout, "[{:3}%] {}: {}", p.percent, p.stage, p.message);
    };
    let report = converter.convert_scene(
        &scene,
        Path::new(&output_vpk),
        &options,
        Some(&mut progress_cb),
        None,
    );

    let _ = writeln!(stdout);
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliLabelResult),
        if report.success {
            tr(lang, TrKey::CliLabelSuccess)
        } else {
            tr(lang, TrKey::CliLabelFailed)
        }
    );
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliConvertSurvivor),
        report.target_survivor.display_name()
    );
    let compiler_display = if report.skipped_compile {
        tr(lang, TrKey::CliConvertSkippedCompile)
    } else if report.compiler_used.is_empty() {
        tr(lang, TrKey::CliValueNone)
    } else {
        report.compiler_used.as_str()
    };
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliConvertCompiler),
        compiler_display
    );

    if let Some(vp) = report.voice_preset_bundled {
        let clips_s = report.bundled_voice_clip_count.to_string();
        let _ = writeln!(
            stdout,
            "{:<16}: {}",
            tr(lang, TrKey::CliConvertVoicePreset),
            tr_fmt(
                lang,
                TrKey::CliConvertVoiceSummary,
                &[
                    ("preset", voice_preset_localized_name(lang, vp)),
                    ("clips", &clips_s),
                ],
            )
        );
    } else if let Some(ref custom_dir) = report.custom_voice_dir_bundled {
        let clips_s = report.bundled_voice_clip_count.to_string();
        let _ = writeln!(
            stdout,
            "{:<16}: {} ({} clips)",
            tr(lang, TrKey::CliConvertVoicePreset),
            tr_fmt(
                lang,
                TrKey::CliConvertCustomVoiceDir,
                &[("path", custom_dir)],
            ),
            clips_s
        );
    }

    let orig_s = report.original_bone_count.to_string();
    let final_s = report.final_bone_count.to_string();
    let coll_s = report.collapsed_bone_count.to_string();
    let jiggle_s = report.jiggle_bone_count.to_string();
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliInspectBones),
        tr_fmt(
            lang,
            TrKey::CliConvertBonesSummary,
            &[
                ("orig", &orig_s),
                ("final", &final_s),
                ("collapsed", &coll_s),
                ("jiggle", &jiggle_s),
            ],
        )
    );

    let tris_s = report.exported_triangle_count.to_string();
    let chunks_s = report.exported_mesh_chunks.to_string();
    let bgs_s = report.exported_bodygroups.to_string();
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliInspectGeometry),
        tr_fmt(
            lang,
            TrKey::CliConvertGeometrySummary,
            &[
                ("tris", &tris_s),
                ("chunks", &chunks_s),
                ("bodygroups", &bgs_s),
            ],
        )
    );

    let tex_s = report.exported_texture_count.to_string();
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliConvertTextures),
        tr_fmt(
            lang,
            TrKey::CliConvertTexturesSummary,
            &[("count", &tex_s)],
        )
    );

    let arm_s = format!("{:.1}", report.auto_arm_fold_applied_deg);
    let ground_s = format!("{:.2}", report.auto_ground_offset_inches);
    let varms_s = if report.generated_first_person_arms {
        tr(lang, TrKey::CliValueYes)
    } else {
        tr(lang, TrKey::CliValueNo)
    };
    let _ = writeln!(
        stdout,
        "{:<16}: {}",
        tr(lang, TrKey::CliConvertAutoAlign),
        tr_fmt(
            lang,
            TrKey::CliConvertAutoAlignSummary,
            &[("arm", &arm_s), ("ground", &ground_s), ("varms", varms_s)],
        )
    );

    if report.success && !report.skipped_compile {
        let _ = writeln!(
            stdout,
            "{:<16}: {}",
            tr(lang, TrKey::CliConvertOutputVpk),
            report.output_vpk_path
        );
    }
    if options.keep_working_directory && !report.working_directory.is_empty() {
        let _ = writeln!(
            stdout,
            "{:<16}: {}",
            tr(lang, TrKey::CliConvertWorkDir),
            report.working_directory
        );
    }

    if install_to_addons && report.success && !report.skipped_compile {
        let installed = converter.install_vpk_to_addons(
            Path::new(&report.output_vpk_path),
            options.custom_l4d2_root_path.as_deref(),
            true,
        )?;
        let _ = writeln!(
            stdout,
            "{:<16}: {}",
            tr(lang, TrKey::CliConvertInstalledTo),
            installed.display()
        );
    }

    if !report.warnings.is_empty() {
        let count_s = report.warnings.len().to_string();
        let _ = writeln!(stdout);
        let _ = writeln!(
            stdout,
            "{}",
            tr_fmt(
                lang,
                TrKey::CliConvertWarningsHeader,
                &[("count", &count_s)],
            )
        );
        for w in &report.warnings {
            let _ = writeln!(stdout, "  [{}] {w}", tr(lang, TrKey::CliBadgeWarn));
        }
    }

    if !report.errors.is_empty() {
        let count_s = report.errors.len().to_string();
        let _ = writeln!(stderr);
        let _ = writeln!(
            stderr,
            "{}",
            tr_fmt(lang, TrKey::CliConvertErrorsHeader, &[("count", &count_s)])
        );
        for e in &report.errors {
            let _ = writeln!(stderr, "  [{}] {e}", tr(lang, TrKey::CliBadgeFail));
        }
    }

    if !report.success && !report.compiler_log.trim().is_empty() {
        let _ = writeln!(stderr);
        let _ = writeln!(stderr, "{}", tr(lang, TrKey::CliConvertCompilerLogHeader));
        let _ = writeln!(stderr, "{}", report.compiler_log);
    }

    Ok(if report.success { 0 } else { 1 })
}
