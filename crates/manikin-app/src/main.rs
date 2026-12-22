//! Manikin unified native desktop workbench (`eframe` + `wgpu`) and CLI entry point.
//!
//! Supported modes:
//! - No args: launches the native `eframe` + `wgpu` 4-zone studio window.
//! - `--version` / `-V`: prints version and exits `0`.
//! - `--print-update-config [<outPath>]`: emits pure GitHub Releases update JSON and exits `0`.
//! - `--verify-ui <outDir> [<bundlePath>] [--verify-dpi-scale <f32>] [--verify-size <WxH>]`:
//!   headless cross-platform `wgpu` (`Hardware -> WARP`) 4-language + HiDPI studio verification
//!   capture writing PNGs into `<outDir>`.
//! - `env | environment | doctor | inspect | convert | help | --help | -h`: delegates to
//!   `manikin_cli::run_cli` with parent console attachment on Windows.

#![cfg_attr(target_os = "windows", windows_subsystem = "windows")]

use std::io;
use std::process::ExitCode;

use manikin_app::{classify_launch_mode, AppLaunchMode};

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();

    let mode = match classify_launch_mode(&args) {
        Ok(m) => m,
        Err(err) => {
            attach_console_if_windows();
            eprintln!("{err}");
            return ExitCode::FAILURE;
        }
    };

    if !matches!(mode, AppLaunchMode::GuiWindow) {
        attach_console_if_windows();
    }

    match mode {
        AppLaunchMode::Version => {
            println!("Manikin {}", env!("CARGO_PKG_VERSION"));
            ExitCode::SUCCESS
        }
        AppLaunchMode::PrintUpdateConfig(out_path) => {
            let updater = manikin_app::state::AppUpdaterController::default();
            match updater.format_or_write_update_config(out_path.as_deref()) {
                Ok(out) => {
                    println!("{out}");
                    ExitCode::SUCCESS
                }
                Err(err) => {
                    eprintln!("Failed to write update config: {err}");
                    ExitCode::FAILURE
                }
            }
        }
        AppLaunchMode::CliSubcommand(cli_args) => {
            let code = manikin_cli::run_cli(cli_args, &mut io::stdout(), &mut io::stderr());
            ExitCode::from(code.clamp(0, 255) as u8)
        }
        AppLaunchMode::VerifyUi {
            out_dir,
            bundle_path,
            dpi_scale,
            physical_size,
        } => run_verify_ui_entrypoint(&out_dir, bundle_path.as_deref(), dpi_scale, physical_size),
        AppLaunchMode::GuiWindow => run_gui_entrypoint(),
    }
}

fn attach_console_if_windows() {
    manikin_app::ui::eframe_app::attach_parent_console_if_present();
}

fn run_verify_ui_entrypoint(
    out_dir: &std::path::Path,
    bundle_path: Option<&std::path::Path>,
    dpi_scale: f32,
    physical_size: Option<(u32, u32)>,
) -> ExitCode {
    match manikin_app::ui::eframe_app::run_verify_ui(
        out_dir,
        bundle_path,
        dpi_scale,
        physical_size,
    ) {
        Ok(paths) => {
            for path in paths {
                println!("Captured: {}", path.display());
            }
            ExitCode::SUCCESS
        }
        Err(err) => {
            eprintln!("--verify-ui failed: {err}");
            ExitCode::FAILURE
        }
    }
}

fn run_gui_entrypoint() -> ExitCode {
    match manikin_app::ui::eframe_app::run_native_window() {
        Ok(()) => ExitCode::SUCCESS,
        Err(err) => {
            attach_console_if_windows();
            eprintln!("Manikin GUI failed: {err}");
            ExitCode::FAILURE
        }
    }
}
