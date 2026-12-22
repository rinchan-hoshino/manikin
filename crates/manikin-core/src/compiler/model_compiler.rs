//! Isolated Source Engine MDL compiler runner for `studiomdl.exe` and `nekomdl.exe`.
//! Generates a temporary sandbox `gameinfo.txt` so compiled outputs never touch the real
//! Left 4 Dead 2 installation directory.

use std::fs;
use std::io::{BufRead, BufReader};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};

/// Expected compiled Source Engine model sidecar extensions produced by StudioMDL / NekoMDL.
pub const EXPECTED_MODEL_EXTENSIONS: [&str; 4] = [".mdl", ".vvd", ".dx90.vtx", ".phy"];

/// Result of a single `.qc` compilation run through [`ModelCompiler`].
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct ModelCompileResult {
    pub success: bool,
    pub exit_code: i32,
    pub compiler_path: String,
    pub qc_path: String,
    pub sandbox_game_dir: String,
    pub log: String,
    pub compiled_files: Vec<String>,
    pub error_message: Option<String>,
}

/// Isolated Source Engine MDL compiler runner (`studiomdl.exe` / `nekomdl.exe`).
pub struct ModelCompiler;

impl ModelCompiler {
    /// Builds a sandbox `gameinfo.txt` placing the temporary sandbox directory first in
    /// `SearchPaths` while mounting the real Left 4 Dead 2 game and DLC directories behind it.
    pub fn build_sandbox_game_info(
        _sandbox_game_dir: &Path,
        l4d2_root_path: &str,
        verify_directories_exist: bool,
    ) -> String {
        let normalized_root = l4d2_root_path.trim().trim_end_matches(['/', '\\']);
        const SUB_DIRS: [&str; 6] = [
            "update",
            "left4dead2_dlc3",
            "left4dead2_dlc2",
            "left4dead2_dlc1",
            "left4dead2",
            "hl2",
        ];

        let mut sb = String::with_capacity(1024);
        sb.push_str("\"GameInfo\"\n");
        sb.push_str("{\n");
        sb.push_str("    game        \"Manikin Sandbox\"\n");
        sb.push_str("    FileSystem\n");
        sb.push_str("    {\n");
        sb.push_str("        SteamAppId  550\n");
        sb.push_str("        SearchPaths\n");
        sb.push_str("        {\n");
        sb.push_str("            Game                |gameinfo_path|.\n");

        for sub in SUB_DIRS {
            let full = combine_for_game_info(normalized_root, sub);
            if !verify_directories_exist || Path::new(&full).is_dir() {
                sb.push_str(&format!("            Game                \"{full}\"\n"));
            }
        }

        sb.push_str("        }\n");
        sb.push_str("    }\n");
        sb.push_str("}\n");
        sb
    }

    /// Creates the sandbox directory tree, pre-creates target model parent directories,
    /// and writes `gameinfo.txt`. Returns the path to the generated `gameinfo.txt`.
    pub fn prepare_sandbox_directory<I, S>(
        sandbox_game_dir: impl AsRef<Path>,
        l4d2_root_path: &str,
        relative_model_paths: I,
    ) -> std::io::Result<PathBuf>
    where
        I: IntoIterator<Item = S>,
        S: AsRef<str>,
    {
        let sandbox = sandbox_game_dir.as_ref();
        fs::create_dir_all(sandbox)?;
        let models_root = sandbox.join("models");
        fs::create_dir_all(&models_root)?;

        for rel_model in relative_model_paths {
            let target = join_relative_model_path(&models_root, rel_model.as_ref());
            if let Some(dir) = target.parent() {
                if !dir.as_os_str().is_empty() {
                    fs::create_dir_all(dir)?;
                }
            }
        }

        let game_info_path = sandbox.join("gameinfo.txt");
        let content = Self::build_sandbox_game_info(sandbox, l4d2_root_path, true);
        fs::write(&game_info_path, content.as_bytes())?;
        Ok(game_info_path)
    }

    /// Builds the exact command-line argument vector passed to `studiomdl.exe` / `nekomdl.exe`.
    pub fn build_compile_args(sandbox_game_dir: &Path, qc_path: &Path) -> Vec<String> {
        let full_sandbox = absolutize_path(sandbox_game_dir);
        let full_qc = absolutize_path(qc_path);
        vec![
            "-game".to_owned(),
            full_sandbox.to_string_lossy().into_owned(),
            "-nop4".to_owned(),
            "-verbose".to_owned(),
            full_qc.to_string_lossy().into_owned(),
        ]
    }

    /// Invokes `compiler_exe_path` on `qc_path` inside `sandbox_game_dir`, captures stdout/stderr
    /// concurrently with timeout and cancellation support, and collects compiled outputs.
    #[allow(clippy::too_many_arguments)]
    pub fn compile_qc(
        compiler_exe_path: impl AsRef<Path>,
        qc_path: impl AsRef<Path>,
        sandbox_game_dir: impl AsRef<Path>,
        expected_relative_model_path: &str,
        require_physics_file: bool,
        timeout_ms: u64,
        cancel_flag: Option<&AtomicBool>,
        require_mesh_files: bool,
    ) -> ModelCompileResult {
        let compiler_ref = compiler_exe_path.as_ref();
        let qc_ref = qc_path.as_ref();
        let sandbox_ref = sandbox_game_dir.as_ref();

        if !compiler_ref.is_file() {
            return ModelCompileResult {
                success: false,
                exit_code: -1,
                compiler_path: compiler_ref.to_string_lossy().into_owned(),
                qc_path: qc_ref.to_string_lossy().into_owned(),
                sandbox_game_dir: sandbox_ref.to_string_lossy().into_owned(),
                log: String::new(),
                compiled_files: Vec::new(),
                error_message: Some(format!(
                    "Compiler executable not found: {}",
                    compiler_ref.display()
                )),
            };
        }

        if !qc_ref.is_file() {
            return ModelCompileResult {
                success: false,
                exit_code: -1,
                compiler_path: compiler_ref.to_string_lossy().into_owned(),
                qc_path: qc_ref.to_string_lossy().into_owned(),
                sandbox_game_dir: sandbox_ref.to_string_lossy().into_owned(),
                log: String::new(),
                compiled_files: Vec::new(),
                error_message: Some(format!("QC file not found: {}", qc_ref.display())),
            };
        }

        let full_sandbox = absolutize_path(sandbox_ref);
        let full_qc = absolutize_path(qc_ref);
        let full_compiler = absolutize_path(compiler_ref);

        let full_sandbox_str = full_sandbox.to_string_lossy().into_owned();
        let full_qc_str = full_qc.to_string_lossy().into_owned();
        let full_compiler_str = full_compiler.to_string_lossy().into_owned();

        let expected_mdl_full =
            join_relative_model_path(&full_sandbox.join("models"), expected_relative_model_path);
        if let Some(dir) = expected_mdl_full.parent() {
            let _ = fs::create_dir_all(dir);
        }

        let working_dir = full_qc
            .parent()
            .filter(|p| !p.as_os_str().is_empty())
            .unwrap_or(&full_sandbox);

        let args = Self::build_compile_args(&full_sandbox, &full_qc);
        let mut cmd = Command::new(&full_compiler);
        cmd.args(&args)
            .current_dir(working_dir)
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());

        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            const CREATE_NO_WINDOW: u32 = 0x0800_0000;
            cmd.creation_flags(CREATE_NO_WINDOW);
        }

        let mut child = match cmd.spawn() {
            Ok(c) => c,
            Err(err) => {
                return ModelCompileResult {
                    success: false,
                    exit_code: -1,
                    compiler_path: full_compiler_str,
                    qc_path: full_qc_str,
                    sandbox_game_dir: full_sandbox_str,
                    log: String::new(),
                    compiled_files: Vec::new(),
                    error_message: Some(format!("Compiler invocation failed: {err}")),
                };
            }
        };

        let log_buf = Arc::new(Mutex::new(String::with_capacity(4096)));

        let stdout_handle = child.stdout.take().map(|out| {
            let buf = Arc::clone(&log_buf);
            thread::spawn(move || {
                let reader = BufReader::new(out);
                for line in reader.lines().map_while(Result::ok) {
                    if let Ok(mut guard) = buf.lock() {
                        guard.push_str(&line);
                        guard.push('\n');
                    }
                }
            })
        });

        let stderr_handle = child.stderr.take().map(|err_pipe| {
            let buf = Arc::clone(&log_buf);
            thread::spawn(move || {
                let reader = BufReader::new(err_pipe);
                for line in reader.lines().map_while(Result::ok) {
                    if let Ok(mut guard) = buf.lock() {
                        guard.push_str(&line);
                        guard.push('\n');
                    }
                }
            })
        });

        let deadline = Instant::now() + Duration::from_millis(timeout_ms);
        let mut exit_code: i32 = -1;
        let mut timed_out = false;
        let mut cancelled = false;

        loop {
            if cancel_flag.is_some_and(|c| c.load(Ordering::Relaxed)) {
                cancelled = true;
                let _ = child.kill();
                let _ = child.wait();
                break;
            }

            match child.try_wait() {
                Ok(Some(status)) => {
                    exit_code = status.code().unwrap_or(-1);
                    break;
                }
                Ok(None) => {
                    if Instant::now() >= deadline {
                        timed_out = true;
                        let _ = child.kill();
                        let _ = child.wait();
                        break;
                    }
                    thread::sleep(Duration::from_millis(10));
                }
                Err(err) => {
                    let _ = child.kill();
                    let _ = child.wait();
                    if let Some(h) = stdout_handle {
                        let _ = h.join();
                    }
                    if let Some(h) = stderr_handle {
                        let _ = h.join();
                    }
                    let log = log_buf.lock().map(|g| g.clone()).unwrap_or_default();
                    return ModelCompileResult {
                        success: false,
                        exit_code: -1,
                        compiler_path: full_compiler_str,
                        qc_path: full_qc_str,
                        sandbox_game_dir: full_sandbox_str,
                        log,
                        compiled_files: Vec::new(),
                        error_message: Some(format!("Compiler wait failed: {err}")),
                    };
                }
            }
        }

        if let Some(h) = stdout_handle {
            let _ = h.join();
        }
        if let Some(h) = stderr_handle {
            let _ = h.join();
        }

        let log = log_buf.lock().map(|g| g.clone()).unwrap_or_default();

        if cancelled {
            return ModelCompileResult {
                success: false,
                exit_code: -1,
                compiler_path: full_compiler_str,
                qc_path: full_qc_str,
                sandbox_game_dir: full_sandbox_str,
                log,
                compiled_files: Vec::new(),
                error_message: Some("Compiler invocation cancelled.".to_owned()),
            };
        }

        if timed_out {
            return ModelCompileResult {
                success: false,
                exit_code: -1,
                compiler_path: full_compiler_str,
                qc_path: full_qc_str,
                sandbox_game_dir: full_sandbox_str,
                log,
                compiled_files: Vec::new(),
                error_message: Some(format!("Compiler timed out after {}s.", timeout_ms / 1000)),
            };
        }

        // Collect generated compiled model files inside sandbox.
        let expected_mdl_str = expected_mdl_full.to_string_lossy().into_owned();
        let base_without_ext = if expected_mdl_str.len() >= 4
            && expected_mdl_str[expected_mdl_str.len() - 4..].eq_ignore_ascii_case(".mdl")
        {
            &expected_mdl_str[..expected_mdl_str.len() - 4]
        } else {
            expected_mdl_str.as_str()
        };

        let mut compiled_files: Vec<String> = Vec::new();
        for ext in EXPECTED_MODEL_EXTENSIONS {
            let candidate = format!("{base_without_ext}{ext}");
            if Path::new(&candidate).is_file() {
                compiled_files.push(candidate);
            }
        }

        // Also capture any extra .vtx variants if produced (e.g. .dx80.vtx, .sw.vtx).
        let base_path = Path::new(base_without_ext);
        if let (Some(dir_path), Some(base_name)) = (
            base_path.parent(),
            base_path.file_name().and_then(|n| n.to_str()),
        ) {
            let prefix = format!("{base_name}.");
            if let Ok(entries) = fs::read_dir(dir_path) {
                for entry in entries.flatten() {
                    let path = entry.path();
                    if !path.is_file() {
                        continue;
                    }
                    let Some(file_name) = path.file_name().and_then(|n| n.to_str()) else {
                        continue;
                    };
                    if file_name.len() >= prefix.len()
                        && file_name[..prefix.len()].eq_ignore_ascii_case(&prefix)
                    {
                        let extra = path.to_string_lossy().into_owned();
                        if !compiled_files
                            .iter()
                            .any(|existing| existing.eq_ignore_ascii_case(&extra))
                        {
                            compiled_files.push(extra);
                        }
                    }
                }
            }
        }

        let has_mdl = Path::new(&format!("{base_without_ext}.mdl")).is_file();
        let has_vvd = Path::new(&format!("{base_without_ext}.vvd")).is_file();
        let has_dx90 = Path::new(&format!("{base_without_ext}.dx90.vtx")).is_file();
        let has_phy = Path::new(&format!("{base_without_ext}.phy")).is_file();

        let has_fatal_log_error = log.to_ascii_lowercase().contains("error:")
            && (!has_mdl || (require_mesh_files && (!has_vvd || !has_dx90)));

        let ok = exit_code == 0
            && has_mdl
            && (!require_mesh_files || (has_vvd && has_dx90))
            && (!require_physics_file || has_phy)
            && !has_fatal_log_error;

        let error_message = if ok {
            None
        } else {
            let mut missing = Vec::new();
            if !has_mdl {
                missing.push(".mdl");
            }
            if !has_vvd {
                missing.push(".vvd");
            }
            if !has_dx90 {
                missing.push(".dx90.vtx");
            }
            if require_physics_file && !has_phy {
                missing.push(".phy");
            }
            let missing_desc = if missing.is_empty() {
                String::new()
            } else {
                format!(" Missing outputs: {}.", missing.join(", "))
            };
            let log_excerpt = Self::extract_compiler_error_summary(&log);
            let detail_desc = if log_excerpt.is_empty() {
                String::new()
            } else {
                format!(" Compiler log: {log_excerpt}")
            };
            Some(format!(
                "Compiler exited with code {exit_code}.{missing_desc}{detail_desc}"
            ))
        };

        ModelCompileResult {
            success: ok,
            exit_code,
            compiler_path: full_compiler_str,
            qc_path: full_qc_str,
            sandbox_game_dir: full_sandbox_str,
            log,
            compiled_files,
            error_message,
        }
    }

    /// Extracts up to 4 `ERROR:` lines (case-insensitive) from compiler output, or falls back to
    /// the last 8 non-empty lines joined with `" | "`.
    pub fn extract_compiler_error_summary(log: &str) -> String {
        if log.trim().is_empty() {
            return String::new();
        }

        let lines: Vec<&str> = log
            .lines()
            .map(str::trim)
            .filter(|line| !line.is_empty())
            .collect();
        if lines.is_empty() {
            return String::new();
        }

        let mut error_lines = Vec::new();
        for &line in &lines {
            if line.to_ascii_lowercase().contains("error:") {
                error_lines.push(line);
                if error_lines.len() >= 4 {
                    break;
                }
            }
        }

        if !error_lines.is_empty() {
            return error_lines.join(" | ");
        }

        let tail_start = lines.len().saturating_sub(8);
        lines[tail_start..].join(" | ")
    }
}

fn combine_for_game_info(root: &str, sub_dir: &str) -> String {
    if root.contains('\\') {
        format!("{}\\{}", root.trim_end_matches('\\'), sub_dir)
    } else {
        Path::new(root)
            .join(sub_dir)
            .to_string_lossy()
            .into_owned()
    }
}

fn join_relative_model_path(models_root: &Path, relative_model_path: &str) -> PathBuf {
    let mut out = models_root.to_path_buf();
    for seg in relative_model_path.split(['/', '\\']) {
        if !seg.is_empty() && seg != "." {
            out.push(seg);
        }
    }
    out
}

fn absolutize_path(path: &Path) -> PathBuf {
    let abs = if path.is_absolute() {
        path.to_path_buf()
    } else if let Ok(cwd) = std::env::current_dir() {
        cwd.join(path)
    } else {
        path.to_path_buf()
    };
    crate::path_utils::strip_windows_verbatim_prefix(abs)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn unique_temp_dir(label: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!(
            "manikin_model_compiler_test_{label}_{}_{nanos}",
            std::process::id()
        ));
        fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    #[test]
    fn builds_sandbox_game_info_with_ordered_search_paths() {
        let content = ModelCompiler::build_sandbox_game_info(
            Path::new("/tmp/sandbox"),
            r"D:\Steam\steamapps\common\Left 4 Dead 2",
            false,
        );
        assert!(content.contains("SteamAppId  550"));
        assert!(content.contains("Game                |gameinfo_path|."));
        let update_pos = content
            .find(r#""D:\Steam\steamapps\common\Left 4 Dead 2\update""#)
            .unwrap();
        let dlc3_pos = content
            .find(r#""D:\Steam\steamapps\common\Left 4 Dead 2\left4dead2_dlc3""#)
            .unwrap();
        let l4d2_pos = content
            .find(r#""D:\Steam\steamapps\common\Left 4 Dead 2\left4dead2""#)
            .unwrap();
        let hl2_pos = content
            .find(r#""D:\Steam\steamapps\common\Left 4 Dead 2\hl2""#)
            .unwrap();
        assert!(update_pos < dlc3_pos && dlc3_pos < l4d2_pos && l4d2_pos < hl2_pos);
    }

    #[test]
    fn prepares_sandbox_directory_and_builds_compile_args() {
        let dir = unique_temp_dir("sandbox");
        let l4d2 = dir.join("l4d2");
        fs::create_dir_all(l4d2.join("left4dead2")).unwrap();
        let sandbox = dir.join("sandbox");
        let qc = dir.join("survivor.qc");

        let gameinfo = ModelCompiler::prepare_sandbox_directory(
            &sandbox,
            &l4d2.to_string_lossy(),
            ["survivors/survivor_teenangst.mdl"],
        )
        .unwrap();
        assert!(gameinfo.is_file());
        assert!(sandbox.join("models").join("survivors").is_dir());

        let args = ModelCompiler::build_compile_args(&sandbox, &qc);
        assert_eq!(args.len(), 5);
        assert_eq!(args[0], "-game");
        assert_eq!(args[2], "-nop4");
        assert_eq!(args[3], "-verbose");

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn extracts_compiler_error_summary_prioritizing_error_lines() {
        let with_errors = "info 1\nERROR: too many vertices\nwarn\nerror: missing smd\nERROR: 3\nERROR: 4\nERROR: 5";
        let summary = ModelCompiler::extract_compiler_error_summary(with_errors);
        assert_eq!(
            summary,
            "ERROR: too many vertices | error: missing smd | ERROR: 3 | ERROR: 4"
        );

        let without_errors = (1..=10)
            .map(|i| format!("line {i}"))
            .collect::<Vec<_>>()
            .join("\n");
        let tail = ModelCompiler::extract_compiler_error_summary(&without_errors);
        assert_eq!(
            tail,
            "line 3 | line 4 | line 5 | line 6 | line 7 | line 8 | line 9 | line 10"
        );
    }

    #[test]
    fn compile_qc_reports_missing_compiler_or_qc() {
        let dir = unique_temp_dir("missing");
        let missing_compiler = dir.join("no_studiomdl.exe");
        let qc = dir.join("test.qc");
        fs::write(&qc, b"$modelname \"survivors/test.mdl\"\n").unwrap();

        let r1 = ModelCompiler::compile_qc(
            &missing_compiler,
            &qc,
            &dir,
            "survivors/test.mdl",
            false,
            5_000,
            None,
            true,
        );
        assert!(!r1.success);
        assert_eq!(r1.exit_code, -1);
        assert!(r1
            .error_message
            .as_deref()
            .unwrap_or_default()
            .contains("Compiler executable not found"));

        let fake_compiler = dir.join("fake_compiler");
        fs::write(&fake_compiler, b"").unwrap();
        let r2 = ModelCompiler::compile_qc(
            &fake_compiler,
            dir.join("missing.qc"),
            &dir,
            "survivors/test.mdl",
            false,
            5_000,
            None,
            true,
        );
        assert!(!r2.success);
        assert!(r2
            .error_message
            .as_deref()
            .unwrap_or_default()
            .contains("QC file not found"));

        let _ = fs::remove_dir_all(&dir);
    }
}
