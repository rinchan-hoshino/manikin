//! Zero-friction Unity project auto-bake orchestrator.
//!
//! - Automatically injects/updates `Assets/Editor/ManikinBakedExporter.cs` (v23) from [`crate::embedded::UNITY_BRIDGE_EXPORTER_CS`].
//! - Serves `<0.3s` persistent cached bundles from `Library/ManikinCache/` via [`UnityBakeCache`] without launching Unity.
//! - On cache miss, routes requests through:
//!   1. an open GUI Unity Editor (`Temp/ManikinBridge/request.json` <-> `response.json` IPC handshake),
//!   2. a lazy resident headless Unity IPC worker (`-batchmode -executeMethod ...RunResidentFromCommandLine`), or
//!   3. one-shot `-batchmode -quit` (`BatchProcessFromCommandLine`) when `MANIKIN_DISABLE_RESIDENT_UNITY=1`.

use std::cmp::Ordering;
use std::collections::HashSet;
use std::fs::{self, File};
use std::io::{self, Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::Mutex;
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use once_cell::sync::Lazy;
use regex::Regex;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use thiserror::Error;

use crate::embedded::{BRIDGE_VERSION, UNITY_BRIDGE_EXPORTER_CS};
use crate::importers::bake_cache::{BakeCacheError, UnityBakeCache};
use crate::importers::baked_importer::{BakedImportError, ManikinBakedImporter};
use crate::importers::unity_yaml_scanner::UnityYamlAvatarScanner;
use crate::models::{AvatarPackageEntry, AvatarScene};
use crate::path_utils::{canonicalize_clean, strip_windows_verbatim_prefix};

#[derive(Debug, Error)]
pub enum AutoBakeError {
    #[error("Not a valid Unity project directory: '{0}'")]
    NotUnityProject(String),
    #[error("Unity Editor not found for project version '{0}'. Install Unity via Unity Hub or set UNITY_EDITOR_PATH.")]
    UnityEditorNotFound(String),
    #[error("I/O error in UnityAutoBakeService: {0}")]
    Io(#[from] io::Error),
    #[error("JSON parse error in Unity bridge response: {0}")]
    Json(#[from] serde_json::Error),
    #[error("Unity bridge error: {0}")]
    Bridge(String),
    #[error("Timed out waiting for Unity bridge: {0}")]
    Timeout(String),
    #[error("Baked bundle import error: {0}")]
    Import(#[from] BakedImportError),
    #[error("Bake cache error: {0}")]
    Cache(#[from] BakeCacheError),
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct UnityProjectAvatarInfo {
    pub name: String,
    pub source_type: String,
    pub asset_path: String,
    pub hierarchy_path: String,
    pub is_active_scene: bool,
}

impl UnityProjectAvatarInfo {
    pub fn entry_id(&self) -> String {
        format!("{}|{}|{}", self.source_type, self.asset_path, self.hierarchy_path)
    }

    pub fn display_name(&self) -> String {
        let scene_name = if self.asset_path.trim().is_empty() {
            "Scene"
        } else {
            Path::new(&self.asset_path)
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("Scene")
        };
        let mut label = if self.name.trim().is_empty() {
            scene_name.to_owned()
        } else {
            self.name.clone()
        };

        if let Some(slash) = self.hierarchy_path.rfind('/') {
            if slash > 0 {
                let parent = &self.hierarchy_path[..slash];
                let immediate_parent = parent
                    .rfind('/')
                    .map(|p| &parent[p + 1..])
                    .unwrap_or(parent);
                if !immediate_parent.trim().is_empty()
                    && !immediate_parent.eq_ignore_ascii_case(&self.name)
                {
                    label = format!("{immediate_parent} / {}", self.name);
                }
            }
        }

        let base_label = if scene_name.eq_ignore_ascii_case(&label) {
            label
        } else {
            format!("{scene_name} · {label}")
        };
        if self.is_active_scene {
            format!("{base_label}（当前场景）")
        } else {
            base_label
        }
    }

    pub fn sort_scene_avatars(items: Vec<Self>) -> Vec<Self> {
        let mut filtered: Vec<Self> = items
            .into_iter()
            .filter(|a| a.source_type.eq_ignore_ascii_case("Scene"))
            .collect();
        filtered.sort_by(|a, b| {
            b.is_active_scene
                .cmp(&a.is_active_scene)
                .then_with(|| {
                    let sa = Path::new(&a.asset_path)
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or_default();
                    let sb = Path::new(&b.asset_path)
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or_default();
                    natural_cmp(sa, sb)
                })
                .then_with(|| natural_cmp(&a.display_name(), &b.display_name()))
                .then_with(|| natural_cmp(&a.asset_path, &b.asset_path))
                .then_with(|| natural_cmp(&a.hierarchy_path, &b.hierarchy_path))
        });
        filtered
    }

    pub fn sort_scene_package_entries(entries: Vec<AvatarPackageEntry>) -> Vec<AvatarPackageEntry> {
        let mut filtered: Vec<AvatarPackageEntry> = entries
            .into_iter()
            .filter(|e| e.kind.trim().is_empty() || e.kind.eq_ignore_ascii_case("Scene"))
            .collect();
        filtered.sort_by(|a, b| {
            (b.score >= 100)
                .cmp(&(a.score >= 100))
                .then_with(|| {
                    let sa = Path::new(&a.asset_path)
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or_default();
                    let sb = Path::new(&b.asset_path)
                        .file_stem()
                        .and_then(|s| s.to_str())
                        .unwrap_or_default();
                    natural_cmp(sa, sb)
                })
                .then_with(|| natural_cmp(&a.display_name, &b.display_name))
                .then_with(|| natural_cmp(&a.asset_path, &b.asset_path))
                .then_with(|| {
                    natural_cmp(
                        extract_hierarchy_path(&a.id),
                        extract_hierarchy_path(&b.id),
                    )
                })
        });
        filtered
    }
}

fn extract_hierarchy_path(entry_id: &str) -> &str {
    let mut parts = entry_id.splitn(3, '|');
    match (parts.next(), parts.next(), parts.next()) {
        (Some(_), Some(_), Some(h)) => h,
        _ => entry_id,
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct UnityBakeResult {
    pub output_zip_path: PathBuf,
    pub avatar_name: String,
    pub used_running_editor_ipc: bool,
    pub unity_editor_path: Option<PathBuf>,
    pub log_file_path: Option<PathBuf>,
    pub cache_hit: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct UnityEditorLaunchResult {
    pub already_open: bool,
    pub focused_existing_window: bool,
    pub unity_editor_path: Option<PathBuf>,
    pub process_id: Option<u32>,
    pub project_root: PathBuf,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BridgeRouteAction {
    ReuseResidentWorker,
    RestartResidentWorker,
    UseInteractiveEditorIpc,
    LaunchNewWorker,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct BridgeReadyDetails {
    pub version: i32,
    pub pid: Option<u32>,
    pub mode: Option<String>,
}

struct ResidentUnityWorker {
    project_root: PathBuf,
    child: Child,
    pid: u32,
    unity_exe: PathBuf,
    log_path: PathBuf,
}

static RESIDENT_WORKER: Lazy<Mutex<Option<ResidentUnityWorker>>> = Lazy::new(|| Mutex::new(None));

static EDITOR_VERSION_RE: Lazy<Regex> =
    Lazy::new(|| Regex::new(r"(?i)^m_EditorVersion:\s*(.+)$").unwrap());
static MAJOR_MINOR_RE: Lazy<Regex> = Lazy::new(|| Regex::new(r"^(\d+\.\d+)").unwrap());
static CS_ERROR_RE: Lazy<Regex> = Lazy::new(|| Regex::new(r"(?i)error CS\d+:.*").unwrap());

pub struct UnityAutoBakeService;

impl UnityAutoBakeService {
    pub const EXPECTED_BRIDGE_VERSION: i32 = BRIDGE_VERSION;
    pub const RELATIVE_BRIDGE_SCRIPT_PATH: &'static str = "Assets/Editor/ManikinBakedExporter.cs";

    pub fn is_resident_mode_disabled() -> bool {
        std::env::var("MANIKIN_DISABLE_RESIDENT_UNITY")
            .map(|v| v.trim() == "1")
            .unwrap_or(false)
    }

    pub fn decide_bridge_route(
        has_alive_same_project_resident: bool,
        resident_pid: Option<u32>,
        script_updated: bool,
        ready_version: i32,
        ready_pid: Option<u32>,
        has_interactive_gui_editor: bool,
    ) -> BridgeRouteAction {
        if has_alive_same_project_resident {
            let version_matches = ready_version >= Self::EXPECTED_BRIDGE_VERSION;
            let pid_matches = ready_pid.is_none()
                || resident_pid.is_none()
                || ready_pid == resident_pid;
            if !script_updated && version_matches && pid_matches {
                return BridgeRouteAction::ReuseResidentWorker;
            }
            return BridgeRouteAction::RestartResidentWorker;
        }
        if has_interactive_gui_editor {
            BridgeRouteAction::UseInteractiveEditorIpc
        } else {
            BridgeRouteAction::LaunchNewWorker
        }
    }

    pub fn is_unity_project_directory(path: impl AsRef<Path>) -> bool {
        Self::resolve_unity_project_root(path).is_some()
    }

    /// Resolves a Unity project root from either the project root itself or its `Assets` subdirectory.
    pub fn resolve_unity_project_root(path: impl AsRef<Path>) -> Option<PathBuf> {
        let p = path.as_ref();
        if !p.is_dir() {
            return None;
        }
        let full = canonicalize_clean(p)
            .unwrap_or_else(|_| strip_windows_verbatim_prefix(p.to_path_buf()));
        if has_unity_project_markers(&full) {
            return Some(full);
        }
        if full
            .file_name()
            .and_then(|s| s.to_str())
            .is_some_and(|n| n.eq_ignore_ascii_case("Assets"))
        {
            if let Some(parent) = full.parent() {
                if has_unity_project_markers(parent) {
                    return Some(parent.to_path_buf());
                }
            }
        }
        None
    }

    /// Idempotently installs or updates `Assets/Editor/ManikinBakedExporter.cs` from embedded v23 source.
    /// Returns `Ok(true)` if the file was created or updated, `Ok(false)` if already up to date.
    pub fn ensure_bridge_script_installed(project_root: impl AsRef<Path>) -> io::Result<bool> {
        let target_path = project_root
            .as_ref()
            .join("Assets")
            .join("Editor")
            .join("ManikinBakedExporter.cs");
        if let Some(parent) = target_path.parent() {
            fs::create_dir_all(parent)?;
        }
        if target_path.is_file() {
            if let Ok(existing) = fs::read_to_string(&target_path) {
                if existing == UNITY_BRIDGE_EXPORTER_CS {
                    return Ok(false);
                }
            }
        }
        fs::write(&target_path, UNITY_BRIDGE_EXPORTER_CS.as_bytes())?;
        Ok(true)
    }

    pub fn load_embedded_bridge_script() -> &'static str {
        UNITY_BRIDGE_EXPORTER_CS
    }

    /// Parses `m_EditorVersion` from `ProjectSettings/ProjectVersion.txt`.
    pub fn read_project_unity_version(project_root: impl AsRef<Path>) -> Option<String> {
        let version_file = project_root
            .as_ref()
            .join("ProjectSettings")
            .join("ProjectVersion.txt");
        let text = fs::read_to_string(version_file).ok()?;
        for line in text.lines() {
            if let Some(caps) = EDITOR_VERSION_RE.captures(line.trim()) {
                return Some(caps[1].trim().to_owned());
            }
        }
        None
    }

    pub fn read_bridge_ready_details(project_root: impl AsRef<Path>) -> BridgeReadyDetails {
        let marker_path = project_root
            .as_ref()
            .join("Temp")
            .join("ManikinBridge")
            .join("bridge_ready.txt");
        let Ok(text) = fs::read_to_string(marker_path) else {
            return BridgeReadyDetails::default();
        };
        let mut details = BridgeReadyDetails::default();
        for line in text.lines() {
            let trimmed = line.trim();
            if let Some(rest) = strip_prefix_ic(trimmed, "BridgeVersion=") {
                if let Ok(v) = rest.trim().parse::<i32>() {
                    details.version = v;
                }
            } else if let Some(rest) = strip_prefix_ic(trimmed, "Pid=") {
                if let Ok(p) = rest.trim().parse::<u32>() {
                    details.pid = Some(p);
                }
            } else if let Some(rest) = strip_prefix_ic(trimmed, "Mode=") {
                details.mode = Some(rest.trim().to_owned());
            }
        }
        details
    }

    pub fn serialize_bridge_request(
        request_id: &str,
        action: &str,
        asset_path: &str,
        hierarchy_path: &str,
        output_path: &str,
    ) -> String {
        serde_json::json!({
            "requestId": request_id,
            "action": action,
            "assetPath": asset_path,
            "hierarchyPath": hierarchy_path,
            "outputPath": output_path,
        })
        .to_string()
    }

    pub fn write_file_atomic(target_path: impl AsRef<Path>, content: &str) -> io::Result<()> {
        let target_path = target_path.as_ref();
        if let Some(parent) = target_path.parent() {
            fs::create_dir_all(parent)?;
        }
        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let tmp_name = format!(
            "{}.tmp.{nonce}",
            target_path
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("bridge")
        );
        let tmp_path = target_path.with_file_name(tmp_name);
        fs::write(&tmp_path, content.as_bytes())?;
        fs::rename(&tmp_path, target_path)
    }

    pub fn try_parse_explicit_entry_id(entry_id: &str) -> Option<UnityProjectAvatarInfo> {
        let trimmed = entry_id.trim();
        if trimmed.is_empty() {
            return None;
        }
        let parts: Vec<&str> = trimmed.splitn(3, '|').collect();
        if parts.len() != 3 || parts[0].trim().is_empty() || parts[1].trim().is_empty() {
            return None;
        }
        let hierarchy = parts[2].trim().to_owned();
        let display_name = hierarchy
            .split('/')
            .filter(|s| !s.is_empty())
            .next_back()
            .map(ToOwned::to_owned)
            .unwrap_or_else(|| {
                Path::new(parts[1].trim())
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .unwrap_or("Avatar")
                    .to_owned()
            });
        Some(UnityProjectAvatarInfo {
            name: display_name,
            source_type: parts[0].trim().to_owned(),
            asset_path: parts[1].trim().to_owned(),
            hierarchy_path: hierarchy,
            is_active_scene: false,
        })
    }

    pub fn discover_avatars_fast(project_path: impl AsRef<Path>) -> Vec<UnityProjectAvatarInfo> {
        UnityYamlAvatarScanner::discover_avatars(project_path)
    }

    pub fn has_warm_cache(
        project_path: impl AsRef<Path>,
        entry_id: Option<&str>,
        display_name: Option<&str>,
    ) -> bool {
        let Some(project_root) = Self::resolve_unity_project_root(project_path) else {
            return false;
        };
        let fallback_name = project_root
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or("Avatar");
        let name = display_name
            .filter(|s| !s.trim().is_empty())
            .unwrap_or(fallback_name);
        UnityBakeCache::try_get_cached_bundle(
            &project_root,
            Some(entry_id.unwrap_or_default()),
            Some(name),
            Self::EXPECTED_BRIDGE_VERSION,
        )
        .is_some()
    }

    /// Locates the best matching Unity Editor executable for `target_version`.
    pub fn find_unity_editor_executable(
        target_version: Option<&str>,
        custom_unity_exe_path: Option<&Path>,
    ) -> Option<PathBuf> {
        if let Some(custom) = custom_unity_exe_path {
            if custom.is_file() {
                return Some(strip_windows_verbatim_prefix(custom.to_path_buf()));
            }
        }

        if let Ok(env_path) = std::env::var("UNITY_EDITOR_PATH") {
            let p = strip_windows_verbatim_prefix(PathBuf::from(env_path.trim()));
            if p.is_file() {
                return Some(p);
            }
        }

        let mut candidates: Vec<(String, PathBuf)> = Vec::new();
        let mut seen: HashSet<String> = HashSet::new();
        let mut add_candidate = |version: String, exe: PathBuf| {
            if !exe.is_file() {
                return;
            }
            let norm = canonicalize_clean(&exe)
                .unwrap_or_else(|_| strip_windows_verbatim_prefix(exe));
            let key = norm.to_string_lossy().to_ascii_lowercase();
            if seen.insert(key) {
                candidates.push((version, norm));
            }
        };

        #[cfg(target_os = "windows")]
        {
            if let Ok(appdata) = std::env::var("APPDATA") {
                let hub_dir = PathBuf::from(appdata).join("UnityHub");
                try_collect_from_unity_hub_json(&hub_dir.join("editors-v2.json"), &mut add_candidate);
                try_collect_from_unity_hub_json(&hub_dir.join("editors.json"), &mut add_candidate);
            }
            let mut roots = Vec::new();
            if let Ok(pf) = std::env::var("ProgramFiles") {
                let pf_path = PathBuf::from(&pf);
                roots.push(pf_path.join("Unity").join("Hub").join("Editor"));
                add_candidate(
                    String::new(),
                    pf_path.join("Unity").join("Editor").join("Unity.exe"),
                );
            }
            for drive in ["C:\\", "D:\\", "E:\\", "F:\\"] {
                let d = PathBuf::from(drive);
                if d.exists() {
                    roots.push(d.join("Program Files").join("Unity").join("Hub").join("Editor"));
                    roots.push(d.join("Unity").join("Hub").join("Editor"));
                    roots.push(d.join("UnityHub").join("Editor"));
                    add_candidate(
                        String::new(),
                        d.join("Program Files").join("Unity").join("Editor").join("Unity.exe"),
                    );
                }
            }
            for hub_root in roots {
                if let Ok(entries) = fs::read_dir(&hub_root) {
                    for entry in entries.flatten() {
                        let ver = entry.file_name().to_string_lossy().to_string();
                        let exe = entry.path().join("Editor").join("Unity.exe");
                        add_candidate(ver, exe);
                    }
                }
            }
        }

        #[cfg(target_os = "macos")]
        {
            let mac_hub = Path::new("/Applications/Unity/Hub/Editor");
            if let Ok(entries) = fs::read_dir(mac_hub) {
                for entry in entries.flatten() {
                    let ver = entry.file_name().to_string_lossy().to_string();
                    let exe = entry
                        .path()
                        .join("Unity.app")
                        .join("Contents")
                        .join("MacOS")
                        .join("Unity");
                    add_candidate(ver, exe);
                }
            }
            add_candidate(
                String::new(),
                PathBuf::from("/Applications/Unity/Unity.app/Contents/MacOS/Unity"),
            );
        }

        #[cfg(all(not(target_os = "windows"), not(target_os = "macos")))]
        {
            if let Ok(home) = std::env::var("HOME") {
                let linux_hub = PathBuf::from(home).join("Unity").join("Hub").join("Editor");
                if let Ok(entries) = fs::read_dir(linux_hub) {
                    for entry in entries.flatten() {
                        let ver = entry.file_name().to_string_lossy().to_string();
                        let exe = entry.path().join("Editor").join("Unity");
                        add_candidate(ver, exe);
                    }
                }
            }
        }

        if candidates.is_empty() {
            return None;
        }

        if let Some(target) = target_version.map(str::trim).filter(|s| !s.is_empty()) {
            if let Some((_, exe)) = candidates
                .iter()
                .find(|(v, _)| v.eq_ignore_ascii_case(target))
            {
                return Some(exe.clone());
            }
            if let Some(mm) = extract_major_minor(target) {
                let mut same_minor: Vec<_> = candidates
                    .iter()
                    .filter(|(v, _)| {
                        extract_major_minor(v)
                            .is_some_and(|vm| vm.eq_ignore_ascii_case(&mm))
                    })
                    .collect();
                same_minor.sort_by(|a, b| b.0.to_ascii_lowercase().cmp(&a.0.to_ascii_lowercase()));
                if let Some((_, exe)) = same_minor.first() {
                    return Some((*exe).clone());
                }
            }
        }

        let mut preferred_2022: Vec<_> = candidates
            .iter()
            .filter(|(v, _)| v.to_ascii_lowercase().starts_with("2022.3."))
            .collect();
        preferred_2022.sort_by(|a, b| b.0.to_ascii_lowercase().cmp(&a.0.to_ascii_lowercase()));
        if let Some((_, exe)) = preferred_2022.first() {
            return Some((*exe).clone());
        }

        candidates.sort_by(|a, b| b.0.to_ascii_lowercase().cmp(&a.0.to_ascii_lowercase()));
        candidates.into_iter().next().map(|(_, exe)| exe)
    }

    pub fn shutdown_resident_worker() {
        let worker = {
            let mut guard = RESIDENT_WORKER.lock().unwrap_or_else(|e| e.into_inner());
            guard.take()
        };
        if let Some(worker) = worker {
            terminate_resident_worker(worker);
        }
    }

    pub fn analyze_batch_failure_log_text(log_content: &str) -> (bool, Option<String>) {
        let lines: Vec<&str> = log_content.lines().collect();
        let mut compile_errors = Vec::new();
        for line in &lines {
            let trimmed = line.trim();
            if CS_ERROR_RE.is_match(trimmed) {
                compile_errors.push(trimmed.to_owned());
                if compile_errors.len() >= 5 {
                    break;
                }
            }
        }
        if !compile_errors.is_empty() {
            return (true, Some(compile_errors.join("\n")));
        }

        // If Unity's Licensing Client recovered later in the same log, ignore earlier
        // transient `[Licensing::Client] Error: Code 500` lines so they never mask the real fault.
        let licensing_resolved_at = lines.iter().rposition(|line| {
            let trimmed = line.trim();
            trimmed.contains("[Licensing::Client] Successfully resolved entitlements")
                || trimmed.contains("Serial number assigned to:")
        });

        let mut fallback_exit_line: Option<String> = None;
        for (idx, line) in lines.iter().enumerate().rev() {
            let trimmed = line.trim();
            if trimmed.is_empty() {
                continue;
            }
            if licensing_resolved_at.is_some_and(|resolved_idx| idx < resolved_idx)
                && trimmed.contains("[Licensing::Client]")
                && trimmed.contains("Error: Code 500")
            {
                continue;
            }
            let lower = trimmed.to_ascii_lowercase();
            let is_high_signal_fatal = trimmed.contains("Failed to resolve packages:")
                || (trimmed.contains("CreateDirectory") && lower.contains("failed"))
                || lower.contains("fatal error")
                || trimmed.contains("CompilerError")
                || trimmed.contains("Aborting batchmode")
                || trimmed.contains("Exception:")
                || trimmed.contains("Error:");
            if is_high_signal_fatal {
                return (false, Some(trimmed.to_owned()));
            }
            if fallback_exit_line.is_none()
                && trimmed.contains("Exiting without the bug reporter")
            {
                fallback_exit_line = Some(trimmed.to_owned());
            }
        }
        (false, fallback_exit_line)
    }

    /// Exports an avatar from a Unity project using local LRU-24 cache, live Editor IPC,
    /// resident headless Unity worker, or one-shot `-batchmode -quit`.
    pub fn export_avatar(
        project_path: impl AsRef<Path>,
        avatar: Option<&UnityProjectAvatarInfo>,
        output_zip_path: Option<&Path>,
        custom_unity_exe_path: Option<&Path>,
        force_rebake: bool,
        mut on_progress: Option<&mut dyn FnMut(&str)>,
    ) -> Result<UnityBakeResult, AutoBakeError> {
        let project_root = Self::resolve_unity_project_root(&project_path).ok_or_else(|| {
            AutoBakeError::NotUnityProject(project_path.as_ref().display().to_string())
        })?;

        let cache_entry_key = avatar.map(UnityProjectAvatarInfo::entry_id).unwrap_or_default();
        let cache_display_name = avatar
            .map(|a| a.name.clone())
            .unwrap_or_else(|| {
                project_root
                    .file_name()
                    .and_then(|s| s.to_str())
                    .unwrap_or("Avatar")
                    .to_owned()
            });

        let bypass_cache = should_bypass_cache_for_interactive_editor(&project_root);
        if !force_rebake && !bypass_cache {
            if let Some((cached_zip_path, cached_avatar_name)) =
                UnityBakeCache::try_get_cached_bundle(
                    &project_root,
                    Some(&cache_entry_key),
                    Some(&cache_display_name),
                    Self::EXPECTED_BRIDGE_VERSION,
                )
            {
                if let Some(cb) = on_progress.as_deref_mut() {
                    cb(UnityBakeCache::CACHE_HIT_PROGRESS_MESSAGE);
                }
                let final_path = if let Some(req_out) = output_zip_path {
                    if let Some(parent) = req_out.parent() {
                        fs::create_dir_all(parent)?;
                    }
                    let same = canonicalize_clean(req_out)
                        .ok()
                        .zip(canonicalize_clean(&cached_zip_path).ok())
                        .is_some_and(|(a, b)| a == b);
                    if !same {
                        fs::copy(&cached_zip_path, req_out)?;
                    }
                    req_out.to_path_buf()
                } else {
                    cached_zip_path
                };

                let resolved_name = cached_avatar_name
                    .filter(|s| !s.trim().is_empty())
                    .unwrap_or(cache_display_name);
                return Ok(UnityBakeResult {
                    output_zip_path: final_path,
                    avatar_name: resolved_name,
                    used_running_editor_ipc: false,
                    unity_editor_path: None,
                    log_file_path: None,
                    cache_hit: true,
                });
            }
        }

        let resolved_output = strip_windows_verbatim_prefix(if let Some(req_out) = output_zip_path {
            req_out.to_path_buf()
        } else {
            let ts = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_secs())
                .unwrap_or(0);
            std::env::temp_dir()
                .join("ManikinUnityBake")
                .join(format!("{}_{ts}.manikin.zip", sanitize_file_name(&cache_display_name)))
        });
        if let Some(parent) = resolved_output.parent() {
            fs::create_dir_all(parent)?;
        }

        let (resp, used_ipc, unity_exe, log_path) = send_bridge_request(
            &project_root,
            "export_avatar",
            avatar.map(|a| a.asset_path.as_str()).unwrap_or(""),
            avatar.map(|a| a.hierarchy_path.as_str()).unwrap_or(""),
            &resolved_output.to_string_lossy(),
            custom_unity_exe_path,
            on_progress,
        )?;

        ensure_response_ok(&resp)?;

        let out_path = resp
            .get("outputPath")
            .and_then(Value::as_str)
            .filter(|s| !s.trim().is_empty())
            .map(PathBuf::from)
            .unwrap_or(resolved_output);
        let avatar_name = resp
            .get("avatarName")
            .and_then(Value::as_str)
            .filter(|s| !s.trim().is_empty())
            .map(ToOwned::to_owned)
            .unwrap_or(cache_display_name.clone());

        if !out_path.is_file() {
            return Err(AutoBakeError::Bridge(format!(
                "Unity reported export success but output bundle was not found at '{}'.",
                out_path.display()
            )));
        }

        let mut returned_path = out_path.clone();
        if UnityBakeCache::is_valid_cached_bundle(&out_path, Self::EXPECTED_BRIDGE_VERSION) {
            if let Ok(stored) = UnityBakeCache::store_bundle_atomic(
                &project_root,
                Some(&cache_entry_key),
                Some(&cache_display_name),
                &out_path,
                Self::EXPECTED_BRIDGE_VERSION,
                UnityBakeCache::MAX_CACHED_BUNDLES,
            ) {
                if output_zip_path.is_none() {
                    returned_path = stored;
                }
            }
        }

        Ok(UnityBakeResult {
            output_zip_path: returned_path,
            avatar_name,
            used_running_editor_ipc: used_ipc,
            unity_editor_path: unity_exe,
            log_file_path: log_path,
            cache_hit: false,
        })
    }

    /// Auto-bakes and imports a Unity project directory into an [`AvatarScene`].
    pub fn import_unity_project(
        project_path: impl AsRef<Path>,
        entry_id: Option<&str>,
        custom_unity_exe_path: Option<&Path>,
        force_rebake: bool,
    ) -> Result<AvatarScene, AutoBakeError> {
        let avatars = Self::discover_avatars_fast(&project_path);
        let chosen = if let Some(eid) = entry_id.filter(|s| !s.trim().is_empty()) {
            avatars
                .iter()
                .find(|a| a.entry_id().eq_ignore_ascii_case(eid))
                .cloned()
                .or_else(|| Self::try_parse_explicit_entry_id(eid))
        } else {
            avatars.first().cloned()
        };

        let result = Self::export_avatar(
            &project_path,
            chosen.as_ref(),
            None,
            custom_unity_exe_path,
            force_rebake,
            None,
        )?;
        let mut scene = ManikinBakedImporter::import(&result.output_zip_path)?;
        scene.available_entries = avatars
            .iter()
            .map(|a| AvatarPackageEntry {
                id: a.entry_id(),
                display_name: a.display_name(),
                asset_path: a.asset_path.clone(),
                kind: a.source_type.clone(),
                score: if a.is_active_scene { 100 } else { 50 },
            })
            .collect();
        scene.selected_entry_id = chosen.map(|c| c.entry_id());
        Ok(scene)
    }
}

fn has_unity_project_markers(dir: &Path) -> bool {
    dir.join("Assets").is_dir() && dir.join("ProjectSettings").is_dir()
}

fn strip_prefix_ic<'a>(s: &'a str, prefix: &str) -> Option<&'a str> {
    if s.len() >= prefix.len() && s[..prefix.len()].eq_ignore_ascii_case(prefix) {
        Some(&s[prefix.len()..])
    } else {
        None
    }
}

fn extract_major_minor(version: &str) -> Option<String> {
    MAJOR_MINOR_RE
        .captures(version.trim())
        .map(|c| c[1].to_owned())
}

fn sanitize_file_name(name: &str) -> String {
    let cleaned: String = name
        .chars()
        .map(|c| {
            if c.is_alphanumeric() || c == '_' || c == '-' {
                c
            } else {
                '_'
            }
        })
        .collect();
    if cleaned.trim_matches('_').is_empty() {
        "Avatar".to_owned()
    } else {
        cleaned
    }
}

fn natural_cmp(a: &str, b: &str) -> Ordering {
    let mut ia = a.chars().peekable();
    let mut ib = b.chars().peekable();

    loop {
        match (ia.peek(), ib.peek()) {
            (None, None) => return Ordering::Equal,
            (None, Some(_)) => return Ordering::Less,
            (Some(_), None) => return Ordering::Greater,
            (Some(&ca), Some(&cb)) => {
                if ca.is_ascii_digit() && cb.is_ascii_digit() {
                    let mut na = String::new();
                    while let Some(&c) = ia.peek() {
                        if c.is_ascii_digit() {
                            na.push(c);
                            ia.next();
                        } else {
                            break;
                        }
                    }
                    let mut nb = String::new();
                    while let Some(&c) = ib.peek() {
                        if c.is_ascii_digit() {
                            nb.push(c);
                            ib.next();
                        } else {
                            break;
                        }
                    }
                    let va = na.trim_start_matches('0');
                    let vb = nb.trim_start_matches('0');
                    let ord = va
                        .len()
                        .cmp(&vb.len())
                        .then_with(|| va.cmp(vb))
                        .then_with(|| na.len().cmp(&nb.len()));
                    if ord != Ordering::Equal {
                        return ord;
                    }
                } else {
                    let la = ca.to_ascii_lowercase();
                    let lb = cb.to_ascii_lowercase();
                    if la != lb {
                        return la.cmp(&lb);
                    }
                    ia.next();
                    ib.next();
                }
            }
        }
    }
}

#[cfg(target_os = "windows")]
fn try_collect_from_unity_hub_json<F>(json_path: &Path, add_candidate: &mut F)
where
    F: FnMut(String, PathBuf),
{
    let Ok(text) = fs::read_to_string(json_path) else {
        return;
    };
    let Ok(val) = serde_json::from_str::<Value>(&text) else {
        return;
    };
    collect_editors_recursive(&val, add_candidate);
}

#[cfg(target_os = "windows")]
fn collect_editors_recursive<F>(elem: &Value, add_candidate: &mut F)
where
    F: FnMut(String, PathBuf),
{
    match elem {
        Value::Object(map) => {
            let ver = map
                .get("version")
                .and_then(Value::as_str)
                .unwrap_or_default();
            if let Some(loc) = map.get("location") {
                if let Some(s) = loc.as_str() {
                    add_candidate(ver.to_owned(), PathBuf::from(s));
                } else if let Some(arr) = loc.as_array() {
                    for item in arr {
                        if let Some(s) = item.as_str() {
                            add_candidate(ver.to_owned(), PathBuf::from(s));
                        }
                    }
                }
            }
            for v in map.values() {
                collect_editors_recursive(v, add_candidate);
            }
        }
        Value::Array(arr) => {
            for item in arr {
                collect_editors_recursive(item, add_candidate);
            }
        }
        _ => {}
    }
}

fn should_bypass_cache_for_interactive_editor(project_root: &Path) -> bool {
    let details = UnityAutoBakeService::read_bridge_ready_details(project_root);
    if details
        .mode
        .as_deref()
        .is_some_and(|m| m.eq_ignore_ascii_case("Resident"))
    {
        return false;
    }
    if details
        .mode
        .as_deref()
        .is_some_and(|m| m.eq_ignore_ascii_case("Editor"))
    {
        return project_root.join("Temp").join("UnityLockfile").exists();
    }
    false
}

fn ensure_response_ok(root: &Value) -> Result<(), AutoBakeError> {
    if root.get("ok").and_then(Value::as_bool) == Some(true) {
        return Ok(());
    }
    let err = root
        .get("error")
        .and_then(Value::as_str)
        .unwrap_or("Unknown Unity bridge error.");
    Err(AutoBakeError::Bridge(err.to_owned()))
}

fn new_request_id(prefix: &str) -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    format!("{prefix}{nanos:x}_{:x}", std::process::id())
}

fn is_child_exited(child: &mut Child) -> bool {
    matches!(child.try_wait(), Ok(Some(_)) | Err(_))
}

fn terminate_resident_worker(mut worker: ResidentUnityWorker) {
    if !is_child_exited(&mut worker.child) {
        let bridge_dir = worker.project_root.join("Temp").join("ManikinBridge");
        if bridge_dir.is_dir() {
            let req = UnityAutoBakeService::serialize_bridge_request(
                &new_request_id("shutdown_"),
                "shutdown",
                "",
                "",
                "",
            );
            let _ = UnityAutoBakeService::write_file_atomic(bridge_dir.join("request.json"), &req);
        }
        let deadline = Instant::now() + Duration::from_secs(2);
        while Instant::now() < deadline {
            if is_child_exited(&mut worker.child) {
                break;
            }
            thread::sleep(Duration::from_millis(100));
        }
        if !is_child_exited(&mut worker.child) {
            let _ = worker.child.kill();
            let _ = worker.child.wait();
        }
    }
    let marker = worker
        .project_root
        .join("Temp")
        .join("ManikinBridge")
        .join("bridge_ready.txt");
    let info = UnityAutoBakeService::read_bridge_ready_details(&worker.project_root);
    if info.pid == Some(worker.pid) && marker.is_file() {
        let _ = fs::remove_file(marker);
    }
}

fn send_bridge_request(
    project_root: &Path,
    action: &str,
    asset_path: &str,
    hierarchy_path: &str,
    output_path: &str,
    custom_unity_exe_path: Option<&Path>,
    mut on_progress: Option<&mut dyn FnMut(&str)>,
) -> Result<(Value, bool, Option<PathBuf>, Option<PathBuf>), AutoBakeError> {
    if let Some(cb) = on_progress.as_deref_mut() {
        cb(&format!(
            "Syncing Manikin UnityBridge v{} script into Assets/Editor/...",
            UnityAutoBakeService::EXPECTED_BRIDGE_VERSION
        ));
    }
    let script_updated = UnityAutoBakeService::ensure_bridge_script_installed(project_root)?;
    let request_id = new_request_id("req_");

    // Check existing resident worker
    let mut existing_same_project_pid: Option<u32> = None;
    {
        let mut guard = RESIDENT_WORKER.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(w) = guard.as_mut() {
            let same = w.project_root == project_root;
            let alive = !is_child_exited(&mut w.child);
            if same && alive {
                existing_same_project_pid = Some(w.pid);
            } else if let Some(stale) = guard.take() {
                drop(guard);
                terminate_resident_worker(stale);
            }
        }
    }

    let ready = UnityAutoBakeService::read_bridge_ready_details(project_root);
    let interactive_editor_open = existing_same_project_pid.is_none()
        && ready
            .mode
            .as_deref()
            .is_some_and(|m| m.eq_ignore_ascii_case("Editor"))
        && project_root.join("Temp").join("UnityLockfile").exists();

    let route = UnityAutoBakeService::decide_bridge_route(
        existing_same_project_pid.is_some(),
        existing_same_project_pid,
        script_updated,
        ready.version,
        ready.pid,
        interactive_editor_open,
    );

    if route == BridgeRouteAction::ReuseResidentWorker {
        let mut guard = RESIDENT_WORKER.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(worker) = guard.as_mut() {
            let doc = send_ipc_to_resident_worker(
                worker,
                &request_id,
                action,
                asset_path,
                hierarchy_path,
                output_path,
            )?;
            return Ok((
                doc,
                true,
                Some(worker.unity_exe.clone()),
                Some(worker.log_path.clone()),
            ));
        }
    }

    if route == BridgeRouteAction::RestartResidentWorker {
        UnityAutoBakeService::shutdown_resident_worker();
    }

    if route == BridgeRouteAction::UseInteractiveEditorIpc {
        let doc = execute_via_running_editor_ipc(
            project_root,
            &request_id,
            action,
            asset_path,
            hierarchy_path,
            output_path,
        )?;
        return Ok((doc, true, None, None));
    }

    let project_ver = UnityAutoBakeService::read_project_unity_version(project_root);
    let unity_exe = UnityAutoBakeService::find_unity_editor_executable(
        project_ver.as_deref(),
        custom_unity_exe_path,
    )
    .ok_or_else(|| {
        AutoBakeError::UnityEditorNotFound(project_ver.unwrap_or_else(|| "unknown".to_owned()))
    })?;

    if UnityAutoBakeService::is_resident_mode_disabled() {
        let (doc, log_path) = execute_via_batchmode(
            project_root,
            &unity_exe,
            &request_id,
            action,
            asset_path,
            hierarchy_path,
            output_path,
        )?;
        return Ok((doc, false, Some(unity_exe), Some(log_path)));
    }

    let (doc, log_path) = execute_via_resident_worker(
        project_root,
        &unity_exe,
        &request_id,
        action,
        asset_path,
        hierarchy_path,
        output_path,
    )?;
    Ok((doc, true, Some(unity_exe), Some(log_path)))
}

fn execute_via_running_editor_ipc(
    project_root: &Path,
    request_id: &str,
    action: &str,
    asset_path: &str,
    hierarchy_path: &str,
    output_path: &str,
) -> Result<Value, AutoBakeError> {
    let bridge_dir = project_root.join("Temp").join("ManikinBridge");
    fs::create_dir_all(&bridge_dir)?;
    let req_path = bridge_dir.join("request.json");
    let resp_path = bridge_dir.join("response.json");

    let _ = fs::remove_file(&resp_path);
    let req_json = UnityAutoBakeService::serialize_bridge_request(
        request_id,
        action,
        asset_path,
        hierarchy_path,
        output_path,
    );
    UnityAutoBakeService::write_file_atomic(&req_path, &req_json)?;

    let deadline = Instant::now() + Duration::from_secs(180);
    while Instant::now() < deadline {
        if let Some(doc) = try_read_matching_response(&resp_path, request_id) {
            let _ = fs::remove_file(&resp_path);
            return Ok(doc);
        }
        thread::sleep(Duration::from_millis(200));
    }

    Err(AutoBakeError::Timeout(format!(
        "Timed out waiting for running Unity Editor IPC to execute '{action}'."
    )))
}

fn execute_via_resident_worker(
    project_root: &Path,
    unity_exe: &Path,
    request_id: &str,
    action: &str,
    asset_path: &str,
    hierarchy_path: &str,
    output_path: &str,
) -> Result<(Value, PathBuf), AutoBakeError> {
    let prefer_gpu = cfg!(any(target_os = "windows", target_os = "macos"));
    if prefer_gpu {
        match launch_resident_worker(project_root, unity_exe, false) {
            Ok(mut worker) => {
                let doc = send_ipc_to_resident_worker(
                    &mut worker,
                    request_id,
                    action,
                    asset_path,
                    hierarchy_path,
                    output_path,
                )?;
                let log_path = worker.log_path.clone();
                *RESIDENT_WORKER.lock().unwrap_or_else(|e| e.into_inner()) = Some(worker);
                return Ok((doc, log_path));
            }
            Err(e) if !action.eq_ignore_ascii_case("discover") => return Err(e),
            Err(_) => {}
        }
    }

    let mut worker = launch_resident_worker(project_root, unity_exe, true)?;
    let doc = send_ipc_to_resident_worker(
        &mut worker,
        request_id,
        action,
        asset_path,
        hierarchy_path,
        output_path,
    )?;
    let log_path = worker.log_path.clone();
    *RESIDENT_WORKER.lock().unwrap_or_else(|e| e.into_inner()) = Some(worker);
    Ok((doc, log_path))
}

fn launch_resident_worker(
    project_root: &Path,
    unity_exe: &Path,
    use_nographics: bool,
) -> Result<ResidentUnityWorker, AutoBakeError> {
    let work_dir = strip_windows_verbatim_prefix(
        std::env::temp_dir()
            .join("ManikinUnityBridge")
            .join(new_request_id("resident_")),
    );
    fs::create_dir_all(&work_dir)?;
    let log_path = work_dir.join("unity_batch.log");
    let clean_project_root = strip_windows_verbatim_prefix(project_root.to_path_buf());
    let clean_unity_exe = strip_windows_verbatim_prefix(unity_exe.to_path_buf());

    let marker_path = clean_project_root
        .join("Temp")
        .join("ManikinBridge")
        .join("bridge_ready.txt");
    let _ = fs::remove_file(&marker_path);

    let mut cmd = Command::new(&clean_unity_exe);
    cmd.arg("-batchmode");
    if use_nographics {
        cmd.arg("-nographics");
    }
    cmd.arg("-projectPath")
        .arg(&clean_project_root)
        .arg("-logFile")
        .arg(&log_path)
        .arg("-executeMethod")
        .arg("Manikin.UnityBridge.ManikinBakedExporter.RunResidentFromCommandLine")
        .arg("-manikinParentPid")
        .arg(std::process::id().to_string())
        .stdout(Stdio::null())
        .stderr(Stdio::null());

    let mut child = cmd.spawn()?;
    let pid = child.id();

    let deadline = Instant::now() + Duration::from_secs(600);
    while Instant::now() < deadline {
        if is_child_exited(&mut child) {
            let log_text = fs::read_to_string(&log_path).unwrap_or_default();
            let (_, summary) = UnityAutoBakeService::analyze_batch_failure_log_text(&log_text);
            return Err(AutoBakeError::Bridge(format!(
                "Resident Unity worker exited early. {} (Log: {})",
                summary.unwrap_or_default(),
                log_path.display()
            )));
        }

        let ready = UnityAutoBakeService::read_bridge_ready_details(project_root);
        if ready.version >= UnityAutoBakeService::EXPECTED_BRIDGE_VERSION && ready.pid == Some(pid)
        {
            if ping_resident_worker(project_root, &mut child) {
                return Ok(ResidentUnityWorker {
                    project_root: project_root.to_path_buf(),
                    child,
                    pid,
                    unity_exe: unity_exe.to_path_buf(),
                    log_path,
                });
            }
        }
        thread::sleep(Duration::from_millis(250));
    }

    let _ = child.kill();
    let _ = child.wait();
    Err(AutoBakeError::Timeout(format!(
        "Timed out waiting for resident Unity IPC worker to initialize. Log: {}",
        log_path.display()
    )))
}

fn ping_resident_worker(project_root: &Path, child: &mut Child) -> bool {
    let bridge_dir = project_root.join("Temp").join("ManikinBridge");
    let req_path = bridge_dir.join("request.json");
    let resp_path = bridge_dir.join("response.json");
    let ping_id = new_request_id("ping_");

    let _ = fs::remove_file(&resp_path);
    let req = UnityAutoBakeService::serialize_bridge_request(&ping_id, "ping", "", "", "");
    if UnityAutoBakeService::write_file_atomic(&req_path, &req).is_err() {
        return false;
    }

    let deadline = Instant::now() + Duration::from_secs(20);
    while Instant::now() < deadline {
        if is_child_exited(child) {
            return false;
        }
        if let Some(doc) = try_read_matching_response(&resp_path, &ping_id) {
            let _ = fs::remove_file(&resp_path);
            return doc.get("ok").and_then(Value::as_bool) == Some(true);
        }
        thread::sleep(Duration::from_millis(150));
    }
    false
}

fn send_ipc_to_resident_worker(
    worker: &mut ResidentUnityWorker,
    request_id: &str,
    action: &str,
    asset_path: &str,
    hierarchy_path: &str,
    output_path: &str,
) -> Result<Value, AutoBakeError> {
    let bridge_dir = worker.project_root.join("Temp").join("ManikinBridge");
    fs::create_dir_all(&bridge_dir)?;
    let req_path = bridge_dir.join("request.json");
    let resp_path = bridge_dir.join("response.json");

    let _ = fs::remove_file(&resp_path);
    let req_json = UnityAutoBakeService::serialize_bridge_request(
        request_id,
        action,
        asset_path,
        hierarchy_path,
        output_path,
    );
    UnityAutoBakeService::write_file_atomic(&req_path, &req_json)?;

    let deadline = Instant::now() + Duration::from_secs(480);
    while Instant::now() < deadline {
        if let Some(doc) = try_read_matching_response(&resp_path, request_id) {
            let _ = fs::remove_file(&resp_path);
            return Ok(doc);
        }
        if is_child_exited(&mut worker.child) {
            let log_text = fs::read_to_string(&worker.log_path).unwrap_or_default();
            let (_, summary) = UnityAutoBakeService::analyze_batch_failure_log_text(&log_text);
            return Err(AutoBakeError::Bridge(format!(
                "Resident Unity worker terminated while executing '{action}'. {} (Log: {})",
                summary.unwrap_or_default(),
                worker.log_path.display()
            )));
        }
        thread::sleep(Duration::from_millis(200));
    }

    Err(AutoBakeError::Timeout(format!(
        "Timed out waiting for resident Unity worker to execute '{action}'. Log: {}",
        worker.log_path.display()
    )))
}

fn execute_via_batchmode(
    project_root: &Path,
    unity_exe: &Path,
    request_id: &str,
    action: &str,
    asset_path: &str,
    hierarchy_path: &str,
    output_path: &str,
) -> Result<(Value, PathBuf), AutoBakeError> {
    let prefer_gpu = cfg!(any(target_os = "windows", target_os = "macos"));
    if prefer_gpu {
        let (doc_opt, log_path, exit_code) = run_single_batch_attempt(
            project_root,
            unity_exe,
            request_id,
            action,
            asset_path,
            hierarchy_path,
            output_path,
            false,
        )?;
        if let Some(doc) = doc_opt {
            return Ok((doc, log_path));
        }
        let log_text = fs::read_to_string(&log_path).unwrap_or_default();
        let (is_compile, summary) = UnityAutoBakeService::analyze_batch_failure_log_text(&log_text);
        if is_compile || !action.eq_ignore_ascii_case("discover") {
            return Err(AutoBakeError::Bridge(format!(
                "Unity batchmode exited ({exit_code}). {} (Log: {})",
                summary.unwrap_or_default(),
                log_path.display()
            )));
        }
    }

    let ng_id = format!("{request_id}_ng");
    let (doc_opt, log_path, exit_code) = run_single_batch_attempt(
        project_root,
        unity_exe,
        &ng_id,
        action,
        asset_path,
        hierarchy_path,
        output_path,
        true,
    )?;
    if let Some(doc) = doc_opt {
        return Ok((doc, log_path));
    }
    let log_text = fs::read_to_string(&log_path).unwrap_or_default();
    let (_, summary) = UnityAutoBakeService::analyze_batch_failure_log_text(&log_text);
    Err(AutoBakeError::Bridge(format!(
        "Unity batchmode (-nographics) exited ({exit_code}). {} (Log: {})",
        summary.unwrap_or_default(),
        log_path.display()
    )))
}

#[allow(clippy::too_many_arguments)]
fn run_single_batch_attempt(
    project_root: &Path,
    unity_exe: &Path,
    attempt_id: &str,
    action: &str,
    asset_path: &str,
    hierarchy_path: &str,
    output_path: &str,
    use_nographics: bool,
) -> Result<(Option<Value>, PathBuf, i32), AutoBakeError> {
    let work_dir = strip_windows_verbatim_prefix(
        std::env::temp_dir()
            .join("ManikinUnityBridge")
            .join(attempt_id),
    );
    fs::create_dir_all(&work_dir)?;

    let req_path = work_dir.join("request.json");
    let resp_path = work_dir.join("response.json");
    let log_path = work_dir.join("unity_batch.log");
    let clean_project_root = strip_windows_verbatim_prefix(project_root.to_path_buf());
    let clean_unity_exe = strip_windows_verbatim_prefix(unity_exe.to_path_buf());

    let req_id_base = attempt_id.strip_suffix("_ng").unwrap_or(attempt_id);
    let req_json = UnityAutoBakeService::serialize_bridge_request(
        req_id_base,
        action,
        asset_path,
        hierarchy_path,
        output_path,
    );
    fs::write(&req_path, req_json.as_bytes())?;

    let mut cmd = Command::new(&clean_unity_exe);
    cmd.arg("-batchmode");
    if use_nographics {
        cmd.arg("-nographics");
    }
    cmd.arg("-quit")
        .arg("-projectPath")
        .arg(&clean_project_root)
        .arg("-logFile")
        .arg(&log_path)
        .arg("-executeMethod")
        .arg("Manikin.UnityBridge.ManikinBakedExporter.BatchProcessFromCommandLine")
        .arg("-manikinRequest")
        .arg(&req_path)
        .arg("-manikinResponse")
        .arg(&resp_path)
        .stdout(Stdio::null())
        .stderr(Stdio::null());

    let status = cmd.status()?;
    let exit_code = status.code().unwrap_or(-1);

    if resp_path.is_file() {
        let json = fs::read_to_string(&resp_path)?;
        let doc: Value = serde_json::from_str(&json)?;
        return Ok((Some(doc), log_path, exit_code));
    }

    Ok((None, log_path, exit_code))
}

fn try_read_matching_response(resp_path: &Path, expected_request_id: &str) -> Option<Value> {
    if !resp_path.is_file() {
        return None;
    }
    let mut file = File::open(resp_path).ok()?;
    let mut buf = String::new();
    file.seek(SeekFrom::Start(0)).ok()?;
    file.read_to_string(&mut buf).ok()?;
    let doc: Value = serde_json::from_str(&buf).ok()?;
    let r_id = doc.get("requestId").and_then(Value::as_str).unwrap_or("");
    if r_id.is_empty() || r_id == expected_request_id {
        Some(doc)
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_unity_proj(label: &str) -> PathBuf {
        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!("manikin_autobake_{label}_{nonce}"));
        fs::create_dir_all(dir.join("Assets")).unwrap();
        fs::create_dir_all(dir.join("ProjectSettings")).unwrap();
        fs::write(
            dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 2022.3.22f1\nm_EditorVersionWithRevision: 2022.3.22f1 (abc)\n",
        )
        .unwrap();
        dir
    }

    #[test]
    fn resolves_project_root_reads_version_and_installs_bridge_v23_idempotently() {
        let proj = temp_unity_proj("bridge");
        assert!(UnityAutoBakeService::is_unity_project_directory(&proj));
        assert!(UnityAutoBakeService::is_unity_project_directory(
            proj.join("Assets")
        ));
        assert_eq!(
            UnityAutoBakeService::read_project_unity_version(&proj).as_deref(),
            Some("2022.3.22f1")
        );

        assert!(UnityAutoBakeService::ensure_bridge_script_installed(&proj).unwrap());
        assert!(!UnityAutoBakeService::ensure_bridge_script_installed(&proj).unwrap());

        let installed =
            fs::read_to_string(proj.join("Assets/Editor/ManikinBakedExporter.cs")).unwrap();
        assert!(installed.contains("BridgeVersion = 23"));

        let _ = fs::remove_dir_all(&proj);
    }

    #[test]
    fn bridge_route_and_ready_marker_and_entry_id_parsing() {
        assert_eq!(
            UnityAutoBakeService::decide_bridge_route(true, Some(100), false, 23, Some(100), false),
            BridgeRouteAction::ReuseResidentWorker
        );
        assert_eq!(
            UnityAutoBakeService::decide_bridge_route(true, Some(100), true, 23, Some(100), false),
            BridgeRouteAction::RestartResidentWorker
        );
        assert_eq!(
            UnityAutoBakeService::decide_bridge_route(false, None, false, 0, None, true),
            BridgeRouteAction::UseInteractiveEditorIpc
        );
        assert_eq!(
            UnityAutoBakeService::decide_bridge_route(false, None, false, 0, None, false),
            BridgeRouteAction::LaunchNewWorker
        );

        let entry = UnityAutoBakeService::try_parse_explicit_entry_id(
            "Scene|Assets/Scenes/Main.unity|Root/Kipfel",
        )
        .unwrap();
        assert_eq!(entry.name, "Kipfel");
        assert_eq!(entry.display_name(), "Main · Root / Kipfel");

        let proj = temp_unity_proj("marker");
        let bridge_dir = proj.join("Temp/ManikinBridge");
        fs::create_dir_all(&bridge_dir).unwrap();
        fs::write(
            bridge_dir.join("bridge_ready.txt"),
            "BridgeVersion=23\nPid=4242\nMode=Resident\n",
        )
        .unwrap();
        let details = UnityAutoBakeService::read_bridge_ready_details(&proj);
        assert_eq!(details.version, 23);
        assert_eq!(details.pid, Some(4242));
        assert_eq!(details.mode.as_deref(), Some("Resident"));

        let _ = fs::remove_dir_all(&proj);
    }

    #[test]
    fn natural_sorting_orders_scene_avatars_numerically() {
        let items = vec![
            UnityProjectAvatarInfo {
                name: "Ava10".into(),
                source_type: "Scene".into(),
                asset_path: "Assets/S2.unity".into(),
                hierarchy_path: "Ava10".into(),
                is_active_scene: false,
            },
            UnityProjectAvatarInfo {
                name: "Ava2".into(),
                source_type: "Scene".into(),
                asset_path: "Assets/S2.unity".into(),
                hierarchy_path: "Ava2".into(),
                is_active_scene: false,
            },
            UnityProjectAvatarInfo {
                name: "Active".into(),
                source_type: "Scene".into(),
                asset_path: "Assets/Z.unity".into(),
                hierarchy_path: "Active".into(),
                is_active_scene: true,
            },
        ];
        let sorted = UnityProjectAvatarInfo::sort_scene_avatars(items);
        assert_eq!(sorted[0].name, "Active");
        assert_eq!(sorted[1].name, "Ava2");
        assert_eq!(sorted[2].name, "Ava10");
    }

    #[test]
    fn batch_failure_log_ignores_recovered_licensing_500_and_surfaces_package_error() {
        let log = "\
[Licensing::Client] Error: Code 500 while verifying Licensing Client signature
[Licensing::Client] Successfully resolved entitlements
[Package Manager] Server::Start -- Port 54321 was selected
CreateDirectory '/?' failed: The filename, directory name, or volume label syntax is incorrect.
Failed to resolve packages: The file [C:\\?\\D:\\projects\\vrchat\\SampleAvatar\\Packages\\manifest.json] cannot be found.
Exiting without the bug reporter. Application will terminate with return code 1
";
        let (is_compile, summary) = UnityAutoBakeService::analyze_batch_failure_log_text(log);
        assert!(!is_compile);
        let summary = summary.expect("expected fatal error summary");
        assert!(
            summary.contains("Failed to resolve packages:"),
            "unexpected summary: {summary}"
        );
        assert!(
            !summary.contains("Code 500"),
            "must not blame recovered Licensing Code 500: {summary}"
        );
    }

    #[test]
    fn batch_failure_log_still_reports_unrecovered_licensing_500() {
        let log = "\
[Licensing::Client] Error: Code 500 while connecting to Licensing Client
Exiting without the bug reporter. Application will terminate with return code 1
";
        let (is_compile, summary) = UnityAutoBakeService::analyze_batch_failure_log_text(log);
        assert!(!is_compile);
        let summary = summary.expect("expected licensing error summary");
        assert!(summary.contains("Code 500"), "unexpected summary: {summary}");
    }
}
