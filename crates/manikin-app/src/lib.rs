//! Native Rust desktop workbench library for Manikin.
//!
//! - [`wgpu_viewport`]: Cross-platform `wgpu` 3D anime viewport math, camera presets, WGSL studio
//!   shaders, CPU skinning & 3-pass draw batching, pure-Rust PNG codec, and offscreen/live render
//!   engine (macOS Metal + Windows DX12 Hardware -> WARP fallback).
//! - [`state`]: Workbench state machine, 8-survivor roster matrix, VGUI 4-portrait studio,
//!   8-preset offline/cloud voice audition player, pure GitHub Releases auto-updater, and
//!   `mpsc` background job queue.
//! - [`ui`]: K-Lab Precision Dark Studio `egui` theme, 4-language Windows/macOS system font chain,
//!   Plan A 4-zone 5-mode studio panels (`header`, `roster_rail`, `right_panel`, `viewport_panel`,
//!   `inspector`, `app`),
//!   embedded K-Lab icon loader, official `eframe` + `egui-wgpu` desktop window host, and
//!   cross-platform offscreen `--verify-ui` compositor.

pub mod state;
pub mod ui;
pub mod wgpu_viewport;

use std::path::PathBuf;

/// Parsed CLI invocation mode for the unified `Manikin.exe` entry point.
#[derive(Debug, Clone, PartialEq)]
pub enum AppLaunchMode {
    /// `--version` / `-V`
    Version,
    /// `--print-update-config [<optionalOutPath>]`
    PrintUpdateConfig(Option<PathBuf>),
    /// `--verify-ui <outDir> [<bundlePath>] [--verify-dpi-scale <f32>] [--verify-size <WxH>]`
    VerifyUi {
        out_dir: PathBuf,
        bundle_path: Option<PathBuf>,
        dpi_scale: f32,
        physical_size: Option<(u32, u32)>,
    },
    /// Unified `manikin-cli` subcommand (`env | environment | doctor | inspect | convert | help | --help | -h`)
    CliSubcommand(Vec<String>),
    /// Default desktop GUI launch (no recognized CLI subcommand/flag).
    GuiWindow,
}

fn parse_verify_size(raw: &str) -> Result<(u32, u32), String> {
    let lower = raw.to_ascii_lowercase();
    let (w_str, h_str) = lower
        .split_once('x')
        .ok_or_else(|| format!("Invalid --verify-size '{raw}': expected <WIDTH>x<HEIGHT> (e.g. 2160x1393)"))?;
    let w: u32 = w_str
        .parse()
        .map_err(|_| format!("Invalid width in --verify-size '{raw}'"))?;
    let h: u32 = h_str
        .parse()
        .map_err(|_| format!("Invalid height in --verify-size '{raw}'"))?;
    if w < 320 || h < 240 || w > 7680 || h > 4320 {
        return Err(format!(
            "Out-of-range --verify-size '{raw}': dimensions must be within 320x240..=7680x4320"
        ));
    }
    Ok((w, h))
}

/// Classifies command-line arguments (excluding argv[0]) into an [`AppLaunchMode`].
pub fn classify_launch_mode(args: &[String]) -> Result<AppLaunchMode, String> {
    if args.is_empty() {
        return Ok(AppLaunchMode::GuiWindow);
    }

    if args.iter().any(|a| a == "--version" || a == "-V") {
        return Ok(AppLaunchMode::Version);
    }

    if let Some(idx) = args.iter().position(|a| a == "--print-update-config") {
        let out_path = args
            .get(idx + 1)
            .filter(|s| !s.starts_with('-'))
            .map(PathBuf::from);
        return Ok(AppLaunchMode::PrintUpdateConfig(out_path));
    }

    if let Some(idx) = args.iter().position(|a| a == "--verify-ui") {
        let out_dir = args
            .get(idx + 1)
            .filter(|s| !s.starts_with('-'))
            .map(PathBuf::from)
            .ok_or_else(|| {
                "Usage: Manikin --verify-ui <outDir> [<bundlePath>] [--verify-dpi-scale <f32>] [--verify-size <WxH>]"
                    .to_owned()
            })?;
        let bundle_path = args
            .get(idx + 2)
            .filter(|s| !s.starts_with('-'))
            .map(PathBuf::from);

        let mut dpi_scale = 1.0_f32;
        if let Some(scale_idx) = args.iter().position(|a| a == "--verify-dpi-scale") {
            let raw = args
                .get(scale_idx + 1)
                .ok_or_else(|| "Missing value for --verify-dpi-scale (e.g. 1.5)".to_owned())?;
            let parsed: f32 = raw
                .parse()
                .map_err(|_| format!("Invalid --verify-dpi-scale '{raw}': expected float in 0.5..=4.0"))?;
            if !parsed.is_finite() || !(0.5..=4.0).contains(&parsed) {
                return Err(format!(
                    "Out-of-range --verify-dpi-scale '{raw}': must be within 0.5..=4.0"
                ));
            }
            dpi_scale = parsed;
        }

        let mut physical_size = None;
        if let Some(size_idx) = args.iter().position(|a| a == "--verify-size") {
            let raw = args
                .get(size_idx + 1)
                .ok_or_else(|| "Missing value for --verify-size (e.g. 2160x1393)".to_owned())?;
            physical_size = Some(parse_verify_size(raw)?);
        }

        return Ok(AppLaunchMode::VerifyUi {
            out_dir,
            bundle_path,
            dpi_scale,
            physical_size,
        });
    }

    // Check if the first non-flag or flag token invokes `manikin-cli`.
    let is_cli = args.iter().any(|a| {
        matches!(
            a.as_str(),
            "env"
                | "environment"
                | "doctor"
                | "inspect"
                | "convert"
                | "help"
                | "--help"
                | "-h"
        )
    });
    if is_cli {
        return Ok(AppLaunchMode::CliSubcommand(args.to_vec()));
    }

    Ok(AppLaunchMode::GuiWindow)
}

/// Handles headless CLI utility flags supported by `Manikin.exe` (`--version` / `-V` and
/// `--print-update-config [<optionalOutPath>]`).
///
/// Returns `Some(Ok(stdout_text))` when a CLI flag was handled and the process should exit `0`,
/// `Some(Err(err_text))` when handling failed and the process should exit non-zero, or `None`
/// when another launch mode should proceed.
pub fn handle_cli_flags(args: &[String]) -> Option<Result<String, String>> {
    match classify_launch_mode(args) {
        Ok(AppLaunchMode::Version) => Some(Ok(format!("Manikin {}", env!("CARGO_PKG_VERSION")))),
        Ok(AppLaunchMode::PrintUpdateConfig(out_path)) => {
            let updater = state::AppUpdaterController::default();
            Some(
                updater
                    .format_or_write_update_config(out_path.as_deref())
                    .map_err(|err| format!("Failed to write update config: {err}")),
            )
        }
        Err(err) => Some(Err(err)),
        _ => None,
    }
}
