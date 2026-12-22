//! Zero-barrier environment health checker, cross-drive Steam/L4D2 locator,
//! pure-Rust VPK v1/v2 directory reader, and L4D2 `addons/` survivor slot conflict scanner.

use std::collections::{HashMap, HashSet};
use std::fs::{self, File};
use std::io::{self, BufReader, Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

use byteorder::{LittleEndian, ReadBytesExt};
use manikin_i18n::{tr, tr_fmt, ResolvedLanguage, TrKey};
use once_cell::sync::Lazy;
use regex::Regex;
use serde::{Deserialize, Serialize};

pub use crate::compiler::steam_locator::{L4d2EnvironmentInfo, SteamLocator};
use crate::embedded::SurvivorCatalog;
use crate::formats::vpk_writer::VPK_SIGNATURE;
use crate::importers::unity_auto_bake::UnityAutoBakeService;
use crate::models::SurvivorId;

/// Status of an individual Environment Doctor check.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum DoctorStatus {
    Pass,
    Warning,
    Error,
}

/// Interactive remediation action suggested by an Environment Doctor check.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum DoctorActionKind {
    #[default]
    None,
    LocateUnity,
    LocateL4d2,
    LocateUnityProject,
    OpenUnityDownloadGuide,
    OpenAddonsFolder,
    RetryCheck,
}

/// Single localized check entry in an [`EnvironmentDoctorReport`].
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct EnvironmentCheckItem {
    pub id: String,
    pub title: String,
    pub status: DoctorStatus,
    pub summary: String,
    pub detail: String,
    pub detected_path: Option<String>,
    pub action_kind: DoctorActionKind,
    pub action_label: Option<String>,
}

/// Complete localized environment diagnosis report.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct EnvironmentDoctorReport {
    pub language_tag: String,
    pub checks: Vec<EnvironmentCheckItem>,
    pub l4d2_env: L4d2EnvironmentInfo,
    pub unity_editor_path: Option<String>,
    pub project_unity_version: Option<String>,
    pub has_vrc_sdk_avatars: bool,
    pub is_interactive_unity_editor_connected: bool,
    pub is_addons_writable: bool,
    pub is_compiler_valid: bool,
    pub headline: String,
}

impl EnvironmentDoctorReport {
    pub fn error_count(&self) -> usize {
        self.checks
            .iter()
            .filter(|c| c.status == DoctorStatus::Error)
            .count()
    }

    pub fn warning_count(&self) -> usize {
        self.checks
            .iter()
            .filter(|c| c.status == DoctorStatus::Warning)
            .count()
    }

    pub fn pass_count(&self) -> usize {
        self.checks
            .iter()
            .filter(|c| c.status == DoctorStatus::Pass)
            .count()
    }

    pub fn is_ready_to_convert(&self) -> bool {
        self.l4d2_env.has_l4d2() && self.is_compiler_valid
    }

    pub fn overall_status(&self) -> DoctorStatus {
        if self.error_count() > 0 {
            DoctorStatus::Error
        } else if self.warning_count() > 0 {
            DoctorStatus::Warning
        } else {
            DoctorStatus::Pass
        }
    }

    pub fn to_plain_text_summary(&self) -> String {
        let mut out = String::with_capacity(512);
        out.push_str(&format!("[EnvironmentDoctor] {}\n", self.headline));
        for item in &self.checks {
            let tag = match item.status {
                DoctorStatus::Pass => "PASS",
                DoctorStatus::Warning => "WARN",
                DoctorStatus::Error => "ERROR",
            };
            out.push_str(&format!("- [{tag}] {}: {}\n", item.title, item.summary));
            if let Some(ref path) = item.detected_path {
                if !path.trim().is_empty() {
                    out.push_str(&format!("  Path: {path}\n"));
                }
            }
        }
        out
    }
}

static ADDON_LIST_ENTRY_REGEX: Lazy<Regex> =
    Lazy::new(|| Regex::new(r#""([^"]+)"\s+"([^"]+)""#).expect("valid addonlist regex"));

// --- Pure-Rust VPK v1/v2 Directory Tree Reader ---

/// Lightweight pure-Rust reader for Valve VPK v1 and v2 directory trees.
pub struct VpkDirectoryReader;

impl VpkDirectoryReader {
    /// Lists all normalized lowercase relative paths (`dir/file.ext`) stored in a VPK v1 or v2 file.
    pub fn list_entries(vpk_path: impl AsRef<Path>) -> io::Result<Vec<String>> {
        let file = File::open(vpk_path)?;
        let mut reader = BufReader::new(file);

        let signature = reader.read_u32::<LittleEndian>()?;
        if signature != VPK_SIGNATURE {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                "invalid VPK signature",
            ));
        }

        let version = reader.read_u32::<LittleEndian>()?;
        let tree_size = reader.read_u32::<LittleEndian>()? as u64;

        let header_size: u64 = match version {
            1 => 12,
            2 => {
                // VPK v2 has 4 additional u32 header fields (16 bytes)
                let _file_data_section_size = reader.read_u32::<LittleEndian>()?;
                let _archive_md5_section_size = reader.read_u32::<LittleEndian>()?;
                let _other_md5_section_size = reader.read_u32::<LittleEndian>()?;
                let _signature_section_size = reader.read_u32::<LittleEndian>()?;
                28
            }
            _ => {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    format!("unsupported VPK version {version}"),
                ));
            }
        };

        let tree_end = header_size.saturating_add(tree_size);
        let mut entries = Vec::new();

        loop {
            if reader.stream_position()? >= tree_end {
                break;
            }
            let ext = read_c_string(&mut reader)?;
            if ext.is_empty() {
                break;
            }

            loop {
                let dir = read_c_string(&mut reader)?;
                if dir.is_empty() {
                    break;
                }

                loop {
                    let filename = read_c_string(&mut reader)?;
                    if filename.is_empty() {
                        break;
                    }

                    // 18-byte VPKDirectoryEntry record:
                    // u32 crc, u16 preload_bytes, u16 archive_index, u32 entry_offset,
                    // u32 entry_length, u16 terminator (0xFFFF)
                    let _crc = reader.read_u32::<LittleEndian>()?;
                    let preload_bytes = reader.read_u16::<LittleEndian>()?;
                    let _archive_index = reader.read_u16::<LittleEndian>()?;
                    let _entry_offset = reader.read_u32::<LittleEndian>()?;
                    let _entry_length = reader.read_u32::<LittleEndian>()?;
                    let _terminator = reader.read_u16::<LittleEndian>()?;

                    if preload_bytes > 0 {
                        reader.seek(SeekFrom::Current(preload_bytes as i64))?;
                    }

                    let norm_dir = dir.trim();
                    let norm_ext = ext.trim();
                    let full_rel = match (norm_dir.is_empty() || norm_dir == " ", norm_ext.is_empty() || norm_ext == " ") {
                        (true, true) => filename.to_ascii_lowercase(),
                        (true, false) => format!("{filename}.{norm_ext}").to_ascii_lowercase(),
                        (false, true) => format!("{norm_dir}/{filename}").to_ascii_lowercase(),
                        (false, false) => {
                            format!("{norm_dir}/{filename}.{norm_ext}").to_ascii_lowercase()
                        }
                    }
                    .replace('\\', "/");

                    entries.push(full_rel);
                }
            }
        }

        Ok(entries)
    }
}

fn read_c_string<R: Read>(reader: &mut R) -> io::Result<String> {
    let mut buf = Vec::with_capacity(32);
    let mut byte = [0u8; 1];
    loop {
        let n = reader.read(&mut byte)?;
        if n == 0 || byte[0] == 0 {
            break;
        }
        buf.push(byte[0]);
        if buf.len() > 4096 {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                "VPK tree string exceeded 4096 bytes",
            ));
        }
    }
    Ok(String::from_utf8_lossy(&buf).into_owned())
}

// --- L4D2 Addon Conflict Scanner ---

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum AddonConflictKind {
    SurvivorModel,
    FirstPersonArms,
    SurvivorAnimation,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct AddonConflictEntry {
    pub survivor: SurvivorId,
    pub vpk_path: String,
    pub relative_key: String,
    pub is_enabled_in_addon_list: bool,
    pub is_workshop: bool,
    pub conflict_kind: AddonConflictKind,
    pub conflicting_internal_path: String,
}

/// Scans Left 4 Dead 2 `addons/` (including `workshop/` and `addonlist.txt`) for enabled VPKs
/// that occupy the same survivor slot (3P model, 1P viewmodel arms, or survivor animation tables).
pub struct L4d2AddonConflictScanner;

impl L4d2AddonConflictScanner {
    pub fn parse_addon_list_txt(content: &str) -> HashMap<String, bool> {
        let mut result = HashMap::new();
        if content.trim().is_empty() {
            return result;
        }

        for caps in ADDON_LIST_ENTRY_REGEX.captures_iter(content) {
            let key = caps.get(1).map(|m| m.as_str().trim()).unwrap_or_default();
            let val = caps.get(2).map(|m| m.as_str().trim()).unwrap_or_default();
            if key.eq_ignore_ascii_case("AddonList") {
                continue;
            }
            if !key.to_ascii_lowercase().ends_with(".vpk") {
                continue;
            }

            let norm = key
                .replace('\\', "/")
                .trim_start_matches('/')
                .to_ascii_lowercase();
            let enabled = val == "1" || val.eq_ignore_ascii_case("true");
            result.insert(norm, enabled);
        }

        result
    }

    pub fn scan_survivor_conflicts(
        addons_dir: Option<&Path>,
        target_survivor: SurvivorId,
        ignore_vpk_path: Option<&Path>,
    ) -> Vec<AddonConflictEntry> {
        let mut conflicts = Vec::new();
        let Some(addons_dir) = addons_dir else {
            return conflicts;
        };
        if !addons_dir.is_dir() {
            return conflicts;
        }

        let info = SurvivorCatalog::get(target_survivor);
        let target_3p = format!("models/{}", info.model_path)
            .replace('\\', "/")
            .to_ascii_lowercase();
        let target_1p = format!("models/{}", info.v_arms_model_path)
            .replace('\\', "/")
            .to_ascii_lowercase();
        let codename = info.codename.to_ascii_lowercase();
        let anim_path = format!("models/survivors/anim_{codename}.mdl");
        let gestures_path = format!("models/survivors/gestures_{codename}.mdl");

        let addon_list_path = addons_dir.join("addonlist.txt");
        let enabled_map = fs::read_to_string(&addon_list_path)
            .map(|c| Self::parse_addon_list_txt(&c))
            .unwrap_or_default();

        let normalized_ignore = ignore_vpk_path.map(normalize_file_key);
        let candidate_vpks = collect_addon_vpks(addons_dir);

        for (full_path, rel_key, is_workshop) in candidate_vpks {
            if let Some(ref ign) = normalized_ignore {
                if normalize_file_key(&full_path) == *ign {
                    continue;
                }
            }

            let rel_lower = rel_key.to_ascii_lowercase();
            let (has_entry, is_enabled) = match enabled_map.get(&rel_lower) {
                Some(&v) => (true, v),
                None => (false, true),
            };
            if has_entry && !is_enabled {
                continue;
            }
            let effective_enabled = !has_entry || is_enabled;

            let Ok(entry_list) = VpkDirectoryReader::list_entries(&full_path) else {
                continue;
            };
            let entry_set: HashSet<String> = entry_list.into_iter().collect();
            let vpk_str = path_to_string(full_path);

            if entry_set.contains(&target_3p) {
                conflicts.push(AddonConflictEntry {
                    survivor: target_survivor,
                    vpk_path: vpk_str.clone(),
                    relative_key: rel_key.clone(),
                    is_enabled_in_addon_list: effective_enabled,
                    is_workshop,
                    conflict_kind: AddonConflictKind::SurvivorModel,
                    conflicting_internal_path: target_3p.clone(),
                });
            } else if entry_set.contains(&target_1p) {
                conflicts.push(AddonConflictEntry {
                    survivor: target_survivor,
                    vpk_path: vpk_str.clone(),
                    relative_key: rel_key.clone(),
                    is_enabled_in_addon_list: effective_enabled,
                    is_workshop,
                    conflict_kind: AddonConflictKind::FirstPersonArms,
                    conflicting_internal_path: target_1p.clone(),
                });
            }

            if entry_set.contains(&anim_path) {
                conflicts.push(AddonConflictEntry {
                    survivor: target_survivor,
                    vpk_path: vpk_str,
                    relative_key: rel_key,
                    is_enabled_in_addon_list: effective_enabled,
                    is_workshop,
                    conflict_kind: AddonConflictKind::SurvivorAnimation,
                    conflicting_internal_path: anim_path.clone(),
                });
            } else if entry_set.contains(&gestures_path) {
                conflicts.push(AddonConflictEntry {
                    survivor: target_survivor,
                    vpk_path: vpk_str,
                    relative_key: rel_key,
                    is_enabled_in_addon_list: effective_enabled,
                    is_workshop,
                    conflict_kind: AddonConflictKind::SurvivorAnimation,
                    conflicting_internal_path: gestures_path.clone(),
                });
            }
        }

        conflicts
    }

    /// Scans all 8 survivors in a single pass for enabled addon collisions.
    pub fn scan_all_survivors(
        addons_dir: Option<&Path>,
        ignore_vpk_path: Option<&Path>,
    ) -> Vec<AddonConflictEntry> {
        let mut all = Vec::new();
        for survivor in SurvivorId::ALL {
            all.extend(Self::scan_survivor_conflicts(
                addons_dir,
                survivor,
                ignore_vpk_path,
            ));
        }
        all
    }
}

fn collect_addon_vpks(addons_dir: &Path) -> Vec<(PathBuf, String, bool)> {
    let mut out = Vec::new();
    if let Ok(entries) = fs::read_dir(addons_dir) {
        for entry in entries.flatten() {
            let path = entry.path();
            if path.is_file()
                && path
                    .extension()
                    .and_then(|e| e.to_str())
                    .is_some_and(|e| e.eq_ignore_ascii_case("vpk"))
            {
                if let Some(name) = path.file_name().and_then(|n| n.to_str()) {
                    out.push((path.clone(), name.to_owned(), false));
                }
            }
        }
    }

    let workshop_dir = addons_dir.join("workshop");
    if workshop_dir.is_dir() {
        if let Ok(entries) = fs::read_dir(&workshop_dir) {
            for entry in entries.flatten() {
                let path = entry.path();
                if path.is_file()
                    && path
                        .extension()
                        .and_then(|e| e.to_str())
                        .is_some_and(|e| e.eq_ignore_ascii_case("vpk"))
                {
                    if let Some(name) = path.file_name().and_then(|n| n.to_str()) {
                        out.push((path.clone(), format!("workshop/{name}"), true));
                    }
                }
            }
        }
    }

    out.sort_by(|a, b| a.1.to_ascii_lowercase().cmp(&b.1.to_ascii_lowercase()));
    out
}

// --- Environment Doctor ---

/// Zero-barrier environment health checker for Manikin:
/// inspects Unity 2022.3 Editor, target Unity project VRCSDK3 Avatars & Lockfile/IPC state,
/// Steam & Left 4 Dead 2 installation, `addons/` write permissions, and compiler integrity.
pub struct EnvironmentDoctor;

impl EnvironmentDoctor {
    pub const UNITY_2022_DOWNLOAD_GUIDE_URL: &'static str =
        "https://creators.vrchat.com/sdk/upgrade/current-unity-version/";

    pub fn diagnose(
        lang: ResolvedLanguage,
        unity_project_path: Option<&Path>,
        custom_unity_exe_path: Option<&Path>,
        custom_l4d2_root: Option<&Path>,
        custom_nekomdl_path: Option<&Path>,
        probe_addons_write: bool,
    ) -> EnvironmentDoctorReport {
        let resolved_project =
            unity_project_path.and_then(UnityAutoBakeService::resolve_unity_project_root);
        let has_project = resolved_project.as_deref().is_some_and(Path::is_dir);
        let project_unity_ver = resolved_project
            .as_deref()
            .and_then(UnityAutoBakeService::read_project_unity_version);

        let unity_exe = UnityAutoBakeService::find_unity_editor_executable(
            Some(project_unity_ver.as_deref().unwrap_or("2022.3.22f1")),
            custom_unity_exe_path,
        );
        let has_unity = unity_exe.as_deref().is_some_and(Path::is_file);
        let unity_exe_str = unity_exe.as_ref().map(|p| path_to_string(p.clone()));
        let is_unity_2022 = has_unity
            && (unity_exe_str
                .as_deref()
                .is_some_and(|s| s.to_ascii_lowercase().contains("2022.3"))
                || project_unity_ver
                    .as_deref()
                    .is_some_and(|v| v.to_ascii_lowercase().starts_with("2022.3")));

        let has_vrc_sdk = resolved_project
            .as_deref()
            .is_some_and(Self::detect_vrc_sdk_avatars);

        let (interactive_connected, bridge_pid) = match resolved_project.as_deref() {
            Some(proj) => {
                let details = UnityAutoBakeService::read_bridge_ready_details(proj);
                let is_resident_or_batch = details.mode.as_deref().is_some_and(|m| {
                    m.eq_ignore_ascii_case("resident") || m.eq_ignore_ascii_case("batch")
                });
                let connected =
                    details.version > 0 && details.pid.is_some() && !is_resident_or_batch;
                (connected, details.pid)
            }
            None => (false, None),
        };
        let lockfile_path = resolved_project
            .as_ref()
            .map(|p| p.join("Temp").join("UnityLockfile"));
        let has_lockfile = lockfile_path.as_deref().is_some_and(Path::is_file);

        let l4d2_env = SteamLocator::locate(custom_l4d2_root, custom_nekomdl_path);
        let addons_writable = l4d2_env.has_l4d2()
            && (!probe_addons_write
                || l4d2_env
                    .addons_dir
                    .as_deref()
                    .is_some_and(|d| Self::probe_directory_writable(Path::new(d))));
        let neko_valid = l4d2_env
            .neko_mdl_path
            .as_deref()
            .is_some_and(|p| Self::validate_compiler_executable(Path::new(p)));
        let studio_valid = l4d2_env
            .studio_mdl_path
            .as_deref()
            .is_some_and(|p| Self::validate_compiler_executable(Path::new(p)));
        let compiler_valid = neko_valid || studio_valid;

        let mut checks = Vec::with_capacity(6);

        // 1. Unity Editor (2022.3.x)
        if has_unity && is_unity_2022 {
            let summary = match project_unity_ver.as_deref() {
                Some(ver) if !ver.trim().is_empty() => {
                    tr_fmt(lang, TrKey::EnvUnityReadyWithVerSummary, &[("version", ver)])
                }
                _ => tr(lang, TrKey::EnvUnityReadySummary).to_owned(),
            };
            checks.push(EnvironmentCheckItem {
                id: "unity_editor".to_owned(),
                title: tr(lang, TrKey::EnvCheckUnityEditorTitle).to_owned(),
                status: DoctorStatus::Pass,
                summary,
                detail: tr(lang, TrKey::EnvUnityReadyDetail).to_owned(),
                detected_path: unity_exe_str.clone(),
                action_kind: DoctorActionKind::None,
                action_label: None,
            });
        } else if has_unity {
            checks.push(EnvironmentCheckItem {
                id: "unity_editor".to_owned(),
                title: tr(lang, TrKey::EnvCheckUnityEditorTitle).to_owned(),
                status: DoctorStatus::Warning,
                summary: tr(lang, TrKey::EnvUnityNon2022Summary).to_owned(),
                detail: tr(lang, TrKey::EnvUnityNon2022Detail).to_owned(),
                detected_path: unity_exe_str.clone(),
                action_kind: DoctorActionKind::LocateUnity,
                action_label: Some(tr(lang, TrKey::EnvActionLocateUnity).to_owned()),
            });
        } else {
            checks.push(EnvironmentCheckItem {
                id: "unity_editor".to_owned(),
                title: tr(lang, TrKey::EnvCheckUnityEditorTitle).to_owned(),
                status: if has_project {
                    DoctorStatus::Error
                } else {
                    DoctorStatus::Warning
                },
                summary: tr(lang, TrKey::EnvUnityMissingSummary).to_owned(),
                detail: tr(lang, TrKey::EnvUnityMissingDetail).to_owned(),
                detected_path: None,
                action_kind: DoctorActionKind::OpenUnityDownloadGuide,
                action_label: Some(tr(lang, TrKey::EnvActionOpenUnityGuide).to_owned()),
            });
        }

        // 2. VRCSDK3 Avatars in target Unity project
        let resolved_project_str = resolved_project.as_ref().map(|p| path_to_string(p.clone()));
        if !has_project {
            checks.push(EnvironmentCheckItem {
                id: "unity_project_sdk".to_owned(),
                title: tr(lang, TrKey::EnvCheckVrcSdkTitle).to_owned(),
                status: DoctorStatus::Pass,
                summary: tr(lang, TrKey::EnvVrcSdkWaitingSummary).to_owned(),
                detail: tr(lang, TrKey::EnvVrcSdkWaitingDetail).to_owned(),
                detected_path: None,
                action_kind: DoctorActionKind::LocateUnityProject,
                action_label: Some(tr(lang, TrKey::EnvActionLocateUnityProject).to_owned()),
            });
        } else if has_vrc_sdk {
            checks.push(EnvironmentCheckItem {
                id: "unity_project_sdk".to_owned(),
                title: tr(lang, TrKey::EnvCheckVrcSdkTitle).to_owned(),
                status: DoctorStatus::Pass,
                summary: tr(lang, TrKey::EnvVrcSdkFoundSummary).to_owned(),
                detail: tr(lang, TrKey::EnvVrcSdkFoundDetail).to_owned(),
                detected_path: resolved_project_str.clone(),
                action_kind: DoctorActionKind::None,
                action_label: None,
            });
        } else {
            checks.push(EnvironmentCheckItem {
                id: "unity_project_sdk".to_owned(),
                title: tr(lang, TrKey::EnvCheckVrcSdkTitle).to_owned(),
                status: DoctorStatus::Error,
                summary: tr(lang, TrKey::EnvVrcSdkMissingSummary).to_owned(),
                detail: tr(lang, TrKey::EnvVrcSdkMissingDetail).to_owned(),
                detected_path: resolved_project_str.clone(),
                action_kind: DoctorActionKind::OpenUnityDownloadGuide,
                action_label: Some(tr(lang, TrKey::EnvActionOpenUnityGuide).to_owned()),
            });
        }

        // 3. Unity Lockfile / IPC connection status
        if !has_project {
            checks.push(EnvironmentCheckItem {
                id: "unity_lockfile".to_owned(),
                title: tr(lang, TrKey::EnvCheckUnityLockfileTitle).to_owned(),
                status: DoctorStatus::Pass,
                summary: tr(lang, TrKey::EnvLockfileReadySummary).to_owned(),
                detail: tr(lang, TrKey::EnvLockfileReadyDetail).to_owned(),
                detected_path: None,
                action_kind: DoctorActionKind::None,
                action_label: None,
            });
        } else if interactive_connected {
            let summary = match bridge_pid {
                Some(pid) if pid > 0 => {
                    let pid_s = pid.to_string();
                    tr_fmt(lang, TrKey::EnvLockfileConnectedPidSummary, &[("pid", &pid_s)])
                }
                _ => tr(lang, TrKey::EnvLockfileConnectedSummary).to_owned(),
            };
            checks.push(EnvironmentCheckItem {
                id: "unity_lockfile".to_owned(),
                title: tr(lang, TrKey::EnvCheckUnityLockfileTitle).to_owned(),
                status: DoctorStatus::Pass,
                summary,
                detail: tr(lang, TrKey::EnvLockfileConnectedDetail).to_owned(),
                detected_path: resolved_project_str.clone(),
                action_kind: DoctorActionKind::None,
                action_label: None,
            });
        } else if has_lockfile {
            checks.push(EnvironmentCheckItem {
                id: "unity_lockfile".to_owned(),
                title: tr(lang, TrKey::EnvCheckUnityLockfileTitle).to_owned(),
                status: DoctorStatus::Warning,
                summary: tr(lang, TrKey::EnvLockfileBusySummary).to_owned(),
                detail: tr(lang, TrKey::EnvLockfileBusyDetail).to_owned(),
                detected_path: lockfile_path.map(path_to_string),
                action_kind: DoctorActionKind::RetryCheck,
                action_label: Some(tr(lang, TrKey::EnvActionRetryCheck).to_owned()),
            });
        } else {
            checks.push(EnvironmentCheckItem {
                id: "unity_lockfile".to_owned(),
                title: tr(lang, TrKey::EnvCheckUnityLockfileTitle).to_owned(),
                status: DoctorStatus::Pass,
                summary: tr(lang, TrKey::EnvLockfileReadySummary).to_owned(),
                detail: tr(lang, TrKey::EnvLockfileIdleDetail).to_owned(),
                detected_path: resolved_project_str,
                action_kind: DoctorActionKind::None,
                action_label: None,
            });
        }

        // 4. Steam & Left 4 Dead 2 installation
        if l4d2_env.has_l4d2() {
            checks.push(EnvironmentCheckItem {
                id: "l4d2_install".to_owned(),
                title: tr(lang, TrKey::EnvCheckSteamL4d2Title).to_owned(),
                status: DoctorStatus::Pass,
                summary: tr(lang, TrKey::EnvL4d2FoundSummary).to_owned(),
                detail: tr(lang, TrKey::EnvL4d2FoundDetail).to_owned(),
                detected_path: l4d2_env.l4d2_root_path.clone(),
                action_kind: DoctorActionKind::None,
                action_label: None,
            });
        } else {
            checks.push(EnvironmentCheckItem {
                id: "l4d2_install".to_owned(),
                title: tr(lang, TrKey::EnvCheckSteamL4d2Title).to_owned(),
                status: DoctorStatus::Error,
                summary: tr(lang, TrKey::EnvL4d2MissingSummary).to_owned(),
                detail: tr(lang, TrKey::EnvL4d2MissingDetail).to_owned(),
                detected_path: None,
                action_kind: DoctorActionKind::LocateL4d2,
                action_label: Some(tr(lang, TrKey::EnvActionLocateL4d2).to_owned()),
            });
        }

        // 5. addons/ write permissions
        if !l4d2_env.has_l4d2() {
            checks.push(EnvironmentCheckItem {
                id: "l4d2_addons_write".to_owned(),
                title: tr(lang, TrKey::EnvCheckAddonsWritableTitle).to_owned(),
                status: DoctorStatus::Warning,
                summary: tr(lang, TrKey::EnvAddonsWaitingSummary).to_owned(),
                detail: tr(lang, TrKey::EnvAddonsWaitingDetail).to_owned(),
                detected_path: None,
                action_kind: DoctorActionKind::LocateL4d2,
                action_label: Some(tr(lang, TrKey::EnvActionLocateL4d2).to_owned()),
            });
        } else if addons_writable {
            checks.push(EnvironmentCheckItem {
                id: "l4d2_addons_write".to_owned(),
                title: tr(lang, TrKey::EnvCheckAddonsWritableTitle).to_owned(),
                status: DoctorStatus::Pass,
                summary: tr(lang, TrKey::EnvAddonsWritableSummary).to_owned(),
                detail: tr(lang, TrKey::EnvAddonsWritableDetail).to_owned(),
                detected_path: l4d2_env.addons_dir.clone(),
                action_kind: DoctorActionKind::OpenAddonsFolder,
                action_label: Some(tr(lang, TrKey::EnvActionOpenAddonsFolder).to_owned()),
            });
        } else {
            checks.push(EnvironmentCheckItem {
                id: "l4d2_addons_write".to_owned(),
                title: tr(lang, TrKey::EnvCheckAddonsWritableTitle).to_owned(),
                status: DoctorStatus::Error,
                summary: tr(lang, TrKey::EnvAddonsUnwritableSummary).to_owned(),
                detail: tr(lang, TrKey::EnvAddonsUnwritableDetail).to_owned(),
                detected_path: l4d2_env.addons_dir.clone(),
                action_kind: DoctorActionKind::OpenAddonsFolder,
                action_label: Some(tr(lang, TrKey::EnvActionOpenAddonsFolder).to_owned()),
            });
        }

        // 6. Compiler toolchain integrity (nekomdl.exe or studiomdl.exe)
        if neko_valid {
            checks.push(EnvironmentCheckItem {
                id: "compiler_tool".to_owned(),
                title: tr(lang, TrKey::EnvCheckCompilerTitle).to_owned(),
                status: DoctorStatus::Pass,
                summary: tr(lang, TrKey::EnvCompilerNekoSummary).to_owned(),
                detail: tr(lang, TrKey::EnvCompilerNekoDetail).to_owned(),
                detected_path: l4d2_env.neko_mdl_path.clone(),
                action_kind: DoctorActionKind::None,
                action_label: None,
            });
        } else if studio_valid {
            checks.push(EnvironmentCheckItem {
                id: "compiler_tool".to_owned(),
                title: tr(lang, TrKey::EnvCheckCompilerTitle).to_owned(),
                status: DoctorStatus::Pass,
                summary: tr(lang, TrKey::EnvCompilerStudioSummary).to_owned(),
                detail: tr(lang, TrKey::EnvCompilerStudioDetail).to_owned(),
                detected_path: l4d2_env.studio_mdl_path.clone(),
                action_kind: DoctorActionKind::None,
                action_label: None,
            });
        } else {
            checks.push(EnvironmentCheckItem {
                id: "compiler_tool".to_owned(),
                title: tr(lang, TrKey::EnvCheckCompilerTitle).to_owned(),
                status: DoctorStatus::Error,
                summary: tr(lang, TrKey::EnvCompilerMissingSummary).to_owned(),
                detail: tr(lang, TrKey::EnvCompilerMissingDetail).to_owned(),
                detected_path: l4d2_env.neko_mdl_path.clone(),
                action_kind: DoctorActionKind::RetryCheck,
                action_label: Some(tr(lang, TrKey::EnvActionRetryCheck).to_owned()),
            });
        }

        let errors = checks
            .iter()
            .filter(|c| c.status == DoctorStatus::Error)
            .count();
        let warnings = checks
            .iter()
            .filter(|c| c.status == DoctorStatus::Warning)
            .count();
        let headline = if errors > 0 {
            let e = errors.to_string();
            tr_fmt(lang, TrKey::EnvHeadlineError, &[("errors", &e)])
        } else if warnings > 0 {
            let w = warnings.to_string();
            tr_fmt(lang, TrKey::EnvHeadlineWarning, &[("warnings", &w)])
        } else {
            tr(lang, TrKey::EnvHeadlinePass).to_owned()
        };

        EnvironmentDoctorReport {
            language_tag: lang.tag().to_owned(),
            checks,
            l4d2_env,
            unity_editor_path: if has_unity { unity_exe_str } else { None },
            project_unity_version: project_unity_ver,
            has_vrc_sdk_avatars: has_vrc_sdk,
            is_interactive_unity_editor_connected: interactive_connected,
            is_addons_writable: addons_writable,
            is_compiler_valid: compiler_valid,
            headline,
        }
    }

    pub fn detect_vrc_sdk_avatars(project_root: &Path) -> bool {
        if !project_root.is_dir() {
            return false;
        }
        if project_root
            .join("Packages")
            .join("com.vrchat.avatars")
            .is_dir()
            || project_root.join("Assets").join("VRCSDK").is_dir()
        {
            return true;
        }

        let manifests = [
            project_root.join("Packages").join("vpm-manifest.json"),
            project_root.join("Packages").join("manifest.json"),
            project_root.join("Packages").join("packages-lock.json"),
        ];
        for manifest in &manifests {
            if let Ok(content) = fs::read_to_string(manifest) {
                if content.to_ascii_lowercase().contains("com.vrchat.avatars") {
                    return true;
                }
            }
        }
        false
    }

    pub fn probe_directory_writable(dir_path: &Path) -> bool {
        if !dir_path.is_dir() {
            let Some(parent) = dir_path.parent() else {
                return false;
            };
            if !parent.is_dir() || fs::create_dir_all(dir_path).is_err() {
                return false;
            }
        }

        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let probe = dir_path.join(format!(
            ".manikin_write_probe_{}_{}.tmp",
            std::process::id(),
            nonce
        ));
        if fs::write(&probe, b"ok").is_err() {
            return false;
        }
        let _ = fs::remove_file(&probe);
        true
    }

    pub fn validate_compiler_executable(exe_path: &Path) -> bool {
        let Ok(meta) = fs::metadata(exe_path) else {
            return false;
        };
        if !meta.is_file() || meta.len() < 4096 {
            return false;
        }

        if exe_path
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("exe"))
        {
            let Ok(mut f) = File::open(exe_path) else {
                return false;
            };
            let mut magic = [0u8; 2];
            if f.read_exact(&mut magic).is_err() || magic != *b"MZ" {
                return false;
            }
        }

        true
    }
}

fn path_to_string(p: PathBuf) -> String {
    p.to_string_lossy().into_owned()
}

fn normalize_file_key(p: &Path) -> String {
    crate::path_utils::canonicalize_clean(p)
        .unwrap_or_else(|_| crate::path_utils::strip_windows_verbatim_prefix(p.to_path_buf()))
        .to_string_lossy()
        .to_ascii_lowercase()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::formats::vpk_writer::{VpkFileEntry, VpkWriter};

    fn make_temp_dir(label: &str) -> PathBuf {
        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!("manikin_env_doctor_{label}_{nonce}"));
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn parses_steam_library_folders_vdf_modern_and_legacy() {
        let vdf = r#"
"libraryfolders"
{
    "0"
    {
        "path"      "C:\\Program Files (x86)\\Steam"
    }
    "1"
    {
        "path"      "D:\\SteamLibrary"
    }
    "2"     "E:\\Games\\Steam"
}
"#;
        let libs = SteamLocator::parse_library_folders_vdf(vdf);
        assert_eq!(libs.len(), 3);
        assert!(libs.iter().any(|p| p == r"C:\Program Files (x86)\Steam"));
        assert!(libs.iter().any(|p| p == r"D:\SteamLibrary"));
        assert!(libs.iter().any(|p| p == r"E:\Games\Steam"));
    }

    #[test]
    fn addon_conflict_scanner_detects_3p_1p_anim_and_respects_addonlist_disable() {
        let root = make_temp_dir("conflicts");
        let addons = root.join("addons");
        let workshop = addons.join("workshop");
        fs::create_dir_all(&workshop).unwrap();

        // 1. Enabled root addon conflicting on Zoey 3P model
        let zoey_vpk = addons.join("zoey_old.vpk");
        VpkWriter::write(
            &[VpkFileEntry::new(
                "models/survivors/survivor_teenangst.mdl",
                b"IDST_DUMMY",
            )],
            &zoey_vpk,
        )
        .unwrap();

        // 2. Disabled addon in addonlist.txt (must be skipped)
        let disabled_vpk = addons.join("zoey_disabled.vpk");
        VpkWriter::write(
            &[VpkFileEntry::new(
                "models/survivors/survivor_teenangst.mdl",
                b"IDST_DISABLED",
            )],
            &disabled_vpk,
        )
        .unwrap();

        // 3. Enabled workshop addon conflicting on Zoey animation table + 1P arms
        let workshop_vpk = workshop.join("999999.vpk");
        VpkWriter::write(
            &[
                VpkFileEntry::new("models/weapons/arms/v_arms_zoey.mdl", b"ARMS"),
                VpkFileEntry::new("models/survivors/anim_teenangst.mdl", b"ANIM"),
            ],
            &workshop_vpk,
        )
        .unwrap();

        // 4. Unrelated Coach addon (must not collide with Zoey)
        let coach_vpk = addons.join("coach_only.vpk");
        VpkWriter::write(
            &[VpkFileEntry::new(
                "models/survivors/survivor_coach.mdl",
                b"COACH",
            )],
            &coach_vpk,
        )
        .unwrap();

        fs::write(
            addons.join("addonlist.txt"),
            "\"AddonList\"\n{\n  \"zoey_old.vpk\" \"1\"\n  \"zoey_disabled.vpk\" \"0\"\n  \"workshop\\\\999999.vpk\" \"1\"\n}\n",
        )
        .unwrap();

        let conflicts =
            L4d2AddonConflictScanner::scan_survivor_conflicts(Some(&addons), SurvivorId::Zoey, None);
        assert_eq!(conflicts.len(), 3);
        assert!(conflicts.iter().any(|c| {
            c.relative_key == "zoey_old.vpk"
                && c.conflict_kind == AddonConflictKind::SurvivorModel
                && !c.is_workshop
        }));
        assert!(conflicts.iter().any(|c| {
            c.relative_key == "workshop/999999.vpk"
                && c.conflict_kind == AddonConflictKind::FirstPersonArms
                && c.is_workshop
        }));
        assert!(conflicts.iter().any(|c| {
            c.relative_key == "workshop/999999.vpk"
                && c.conflict_kind == AddonConflictKind::SurvivorAnimation
                && c.is_workshop
        }));
        assert!(!conflicts.iter().any(|c| c.relative_key == "zoey_disabled.vpk"));

        // Verify ignore_vpk_path skips self
        let after_ignore = L4d2AddonConflictScanner::scan_survivor_conflicts(
            Some(&addons),
            SurvivorId::Zoey,
            Some(&zoey_vpk),
        );
        assert_eq!(after_ignore.len(), 2);

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn environment_doctor_diagnoses_all_four_languages_cleanly() {
        let root = make_temp_dir("doctor");
        let unity_proj = root.join("MyVrcProject");
        fs::create_dir_all(unity_proj.join("Assets")).unwrap();
        fs::create_dir_all(unity_proj.join("ProjectSettings")).unwrap();
        fs::create_dir_all(unity_proj.join("Packages").join("com.vrchat.avatars")).unwrap();
        fs::write(
            unity_proj.join("ProjectSettings").join("ProjectVersion.txt"),
            "m_EditorVersion: 2022.3.22f1\n",
        )
        .unwrap();

        let fake_unity = root.join("2022.3.22f1").join("Unity");
        fs::create_dir_all(fake_unity.parent().unwrap()).unwrap();
        fs::write(&fake_unity, b"fake-unity").unwrap();

        let l4d2_root = root.join("Left 4 Dead 2");
        fs::create_dir_all(l4d2_root.join("left4dead2").join("addons")).unwrap();
        fs::create_dir_all(l4d2_root.join("bin")).unwrap();

        // Valid MZ executable (>= 4096 bytes)
        let mut pe_bytes = vec![0u8; 4096];
        pe_bytes[0] = b'M';
        pe_bytes[1] = b'Z';
        let fake_neko = root.join("nekomdl.exe");
        fs::write(&fake_neko, &pe_bytes).unwrap();

        for lang in ResolvedLanguage::ALL {
            let report = EnvironmentDoctor::diagnose(
                lang,
                Some(&unity_proj),
                Some(&fake_unity),
                Some(&l4d2_root),
                Some(&fake_neko),
                true,
            );
            assert_eq!(report.language_tag, lang.tag());
            assert_eq!(report.checks.len(), 6);
            assert_eq!(report.error_count(), 0);
            assert_eq!(report.warning_count(), 0);
            assert_eq!(report.overall_status(), DoctorStatus::Pass);
            assert!(report.is_ready_to_convert());
            assert!(report.has_vrc_sdk_avatars);
            assert!(report.is_addons_writable);
            assert!(report.is_compiler_valid);
            assert!(!report.headline.trim().is_empty());

            // English output must contain zero CJK characters
            if lang == ResolvedLanguage::En {
                let text = report.to_plain_text_summary();
                assert!(
                    !text.chars().any(|c| ('\u{3000}'..='\u{9FFF}').contains(&c)),
                    "English EnvironmentDoctor report leaked CJK text:\n{text}"
                );
            }
        }

        let _ = fs::remove_dir_all(&root);
    }
}
