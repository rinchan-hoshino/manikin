//! Dual-source auto-updater controller (`AppUpdaterController`).
//!
//! By default targets `https://api.github.com/repos/rinchan-hoshino/manikin/releases/latest`
//! and trusted GitHub release download origins via [`ManikinUpdaterCore`]. When compiled with
//! `MANIKIN_UPDATE_MANIFEST_URL` (and optional `MANIKIN_UPDATE_CHANNEL`), switches cleanly to
//! the configured static JSON manifest feed using the same verification & atomic swap pipeline.

use crate::state::http::http_get_bytes_with_progress;
use manikin_core::importers::UnityAutoBakeService;
use manikin_core::updater::{ManikinUpdaterCore, UpdateSourceKind};
use manikin_i18n::{tr, tr_fmt, ResolvedLanguage, TrKey};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::Arc;
use std::time::Duration;

const MANIFEST_TIMEOUT: Duration = Duration::from_secs(15);
const ARCHIVE_TIMEOUT: Duration = Duration::from_secs(300);
const MAX_ARCHIVE_BYTES: u64 = 256 * 1024 * 1024;

/// Top-bar updater badge state.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum UpdaterUiState {
    #[default]
    Idle,
    Checking,
    UpToDate,
    Downloading,
    VerifyingSha256,
    ReadyToRestart,
    Failed,
}

/// Snapshot of current updater state for UI rendering.
#[derive(Debug, Clone, PartialEq, Eq, Default, Serialize, Deserialize)]
pub struct UpdaterStatusSnapshot {
    pub state: UpdaterUiState,
    pub version: Option<String>,
    pub download_percent: Option<u8>,
    pub message: Option<String>,
}

impl UpdaterStatusSnapshot {
    /// Formats a localized top-bar badge label for the current updater state.
    pub fn localized_label(&self, lang: ResolvedLanguage) -> String {
        match self.state {
            UpdaterUiState::Idle => String::new(),
            UpdaterUiState::Checking => tr(lang, TrKey::UpdaterChecking).to_owned(),
            UpdaterUiState::UpToDate => tr(lang, TrKey::UpdaterUpToDate).to_owned(),
            UpdaterUiState::Downloading => {
                let base = tr(lang, TrKey::UpdaterDownloading);
                match (self.version.as_deref(), self.download_percent) {
                    (Some(v), Some(pct)) => format!("{base} v{v} ({pct}%)"),
                    (Some(v), None) => format!("{base} v{v}"),
                    (None, Some(pct)) => format!("{base} ({pct}%)"),
                    (None, None) => base.to_owned(),
                }
            }
            UpdaterUiState::VerifyingSha256 => tr(lang, TrKey::UpdaterVerifyingSha256).to_owned(),
            UpdaterUiState::ReadyToRestart => {
                let base = tr(lang, TrKey::UpdaterReadyToRestart);
                if let Some(v) = self.version.as_deref() {
                    format!("{base} (v{v})")
                } else {
                    base.to_owned()
                }
            }
            UpdaterUiState::Failed => {
                let base = tr(lang, TrKey::UpdaterFailed);
                if let Some(msg) = self.message.as_deref().filter(|s| !s.is_empty()) {
                    format!("{base}: {msg}")
                } else {
                    base.to_owned()
                }
            }
        }
    }

    pub fn available_banner(&self, lang: ResolvedLanguage) -> Option<String> {
        let ver = self.version.as_deref()?;
        Some(tr_fmt(lang, TrKey::UpdaterAvailableTemplate, &[("version", ver)]))
    }
}

/// Deterministic JSON schema emitted by `--print-update-config [<optionalOutPath>]`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct UpdateConfigJson {
    pub channel: String,
    pub source_kind: UpdateSourceKind,
    pub github_repository: String,
    pub feed_url: String,
    pub allowed_download_prefixes: Vec<String>,
    pub current_version: String,
    pub check_interval_ms: u64,
    pub allow_loopback: bool,
}

/// Dual-source auto-updater controller.
pub struct AppUpdaterController {
    app_dir: PathBuf,
    current_version: String,
    source_kind: UpdateSourceKind,
    channel: String,
    feed_url: String,
    check_interval_ms: u64,
    allow_loopback: bool,
    status: UpdaterStatusSnapshot,
    staged_version: Option<String>,
    applied: bool,
    check_in_flight: Arc<AtomicBool>,
    tx: Sender<UpdaterStatusSnapshot>,
    rx: Receiver<UpdaterStatusSnapshot>,
}

impl Default for AppUpdaterController {
    fn default() -> Self {
        Self::new(None, None)
    }
}

impl AppUpdaterController {
    pub fn new(app_dir: Option<PathBuf>, current_version: Option<String>) -> Self {
        let resolved_dir = app_dir.unwrap_or_else(resolve_app_directory);
        let version = current_version
            .filter(|s| !s.trim().is_empty())
            .unwrap_or_else(|| ManikinUpdaterCore::current_app_version().to_owned());
        let source_kind = ManikinUpdaterCore::resolve_source_kind(None);
        let channel = ManikinUpdaterCore::resolve_update_channel(None, None);
        let feed_url = ManikinUpdaterCore::resolve_release_api_url(None);
        let check_interval_ms = ManikinUpdaterCore::resolve_check_interval_ms(None);
        let allow_loopback = ManikinUpdaterCore::resolve_allow_loopback(None);
        let (tx, rx) = mpsc::channel();

        Self {
            app_dir: resolved_dir,
            current_version: version,
            source_kind,
            channel,
            feed_url,
            check_interval_ms,
            allow_loopback,
            status: UpdaterStatusSnapshot::default(),
            staged_version: None,
            applied: false,
            check_in_flight: Arc::new(AtomicBool::new(false)),
            tx,
            rx,
        }
    }

    /// Overrides the feed URL (e.g. local loopback mock server in tests).
    pub fn with_feed_url(mut self, feed_url: impl Into<String>, allow_loopback: bool) -> Self {
        self.feed_url = feed_url.into();
        self.allow_loopback = allow_loopback;
        self
    }

    /// Overrides source kind and channel (useful for offline dual-mode unit tests).
    pub fn with_source_kind(
        mut self,
        source_kind: UpdateSourceKind,
        channel: impl Into<String>,
    ) -> Self {
        self.source_kind = source_kind;
        self.channel = channel.into();
        self
    }

    pub fn current_version(&self) -> &str {
        &self.current_version
    }

    pub fn feed_url(&self) -> &str {
        &self.feed_url
    }

    pub fn source_kind(&self) -> UpdateSourceKind {
        self.source_kind
    }

    pub fn channel(&self) -> &str {
        &self.channel
    }

    pub fn status(&self) -> &UpdaterStatusSnapshot {
        &self.status
    }

    pub fn staged_version(&self) -> Option<&str> {
        self.staged_version.as_deref()
    }

    pub fn has_staged_update(&self) -> bool {
        !self.applied && self.staged_version.is_some()
    }

    /// Builds the deterministic `--print-update-config` JSON payload.
    pub fn build_update_config(&self) -> UpdateConfigJson {
        UpdateConfigJson {
            channel: self.channel.clone(),
            source_kind: self.source_kind,
            github_repository: ManikinUpdaterCore::GITHUB_REPOSITORY.to_owned(),
            feed_url: self.feed_url.clone(),
            allowed_download_prefixes: ManikinUpdaterCore::resolve_allowed_download_origins(
                &self.feed_url,
                self.source_kind,
            ),
            current_version: self.current_version.clone(),
            check_interval_ms: self.check_interval_ms,
            allow_loopback: self.allow_loopback,
        }
    }

    /// Serializes `--print-update-config` as pretty JSON and optionally writes it to `out_path`.
    pub fn format_or_write_update_config(
        &self,
        out_path: Option<&Path>,
    ) -> Result<String, std::io::Error> {
        let cfg = self.build_update_config();
        let json = serde_json::to_string_pretty(&cfg)
            .map_err(|e| std::io::Error::new(std::io::ErrorKind::Other, e))?;
        if let Some(path) = out_path {
            if let Some(parent) = path.parent() {
                if !parent.as_os_str().is_empty() {
                    std::fs::create_dir_all(parent)?;
                }
            }
            std::fs::write(path, json.as_bytes())?;
        }
        Ok(json)
    }

    /// Cleans up leftover `.old`/`.new` files in `app_dir` on a background thread.
    pub fn cleanup_leftover_files_async(&self) {
        let app_dir = self.app_dir.clone();
        std::thread::spawn(move || {
            ManikinUpdaterCore::cleanup_staged_and_old_files(&app_dir, 20, 250);
        });
    }

    /// Triggers an asynchronous check-for-updates against the GitHub Releases API.
    /// If a newer version is found, downloads, verifies size + SHA-256, extracts, and stages
    /// `.new` binaries in `app_dir`.
    pub fn check_for_updates_async(&mut self, is_manual: bool) {
        if self.has_staged_update() {
            self.status = UpdaterStatusSnapshot {
                state: UpdaterUiState::ReadyToRestart,
                version: self.staged_version.clone(),
                download_percent: Some(100),
                message: None,
            };
            return;
        }

        if self
            .check_in_flight
            .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
            .is_err()
        {
            return;
        }

        if is_manual {
            self.status = UpdaterStatusSnapshot {
                state: UpdaterUiState::Checking,
                version: None,
                download_percent: None,
                message: None,
            };
        }

        let app_dir = self.app_dir.clone();
        let current_version = self.current_version.clone();
        let source_kind = self.source_kind;
        let feed_url = self.feed_url.clone();
        let allow_loopback = self.allow_loopback;
        let in_flight = Arc::clone(&self.check_in_flight);
        let tx = self.tx.clone();

        std::thread::spawn(move || {
            let outcome = run_update_check(
                &app_dir,
                &current_version,
                source_kind,
                &feed_url,
                allow_loopback,
                is_manual,
                &tx,
            );
            if let Err(err_msg) = outcome {
                if is_manual {
                    let _ = tx.send(UpdaterStatusSnapshot {
                        state: UpdaterUiState::Failed,
                        version: None,
                        download_percent: None,
                        message: Some(err_msg),
                    });
                }
            }
            in_flight.store(false, Ordering::Release);
        });
    }

    /// Polls background updater progress events (call once per UI frame).
    /// Returns `true` if status changed.
    pub fn poll(&mut self) -> bool {
        let mut changed = false;
        while let Ok(snapshot) = self.rx.try_recv() {
            if snapshot.state == UpdaterUiState::ReadyToRestart {
                self.staged_version = snapshot.version.clone();
            }
            self.status = snapshot;
            changed = true;
        }
        changed
    }

    /// Shuts down resident Unity worker, atomically swaps `.old`/`.new` binaries, and
    /// launches the updated `Manikin.exe` (returns `true` if swap succeeded).
    pub fn apply_and_restart(&mut self) -> bool {
        if self.applied || self.staged_version.is_none() {
            return false;
        }
        self.applied = true;
        UnityAutoBakeService::shutdown_resident_worker();

        match ManikinUpdaterCore::apply_staged_update(&self.app_dir) {
            Ok(true) => {
                let clean_app_dir =
                    manikin_core::strip_windows_verbatim_prefix(self.app_dir.clone());
                let main_exe = clean_app_dir.join("Manikin.exe");
                if main_exe.is_file() {
                    let _ = std::process::Command::new(&main_exe)
                        .current_dir(&clean_app_dir)
                        .spawn();
                }
                true
            }
            _ => {
                self.applied = false;
                false
            }
        }
    }

    /// Called on normal application exit: silently swaps staged `.old`/`.new` binaries without
    /// relaunching so the next launch runs the updated version.
    pub fn try_apply_silently_on_exit(&mut self) -> bool {
        if self.applied || self.staged_version.is_none() {
            return false;
        }
        self.applied = true;
        match ManikinUpdaterCore::apply_staged_update(&self.app_dir) {
            Ok(true) => true,
            _ => {
                self.applied = false;
                false
            }
        }
    }
}

fn run_update_check(
    app_dir: &Path,
    current_version: &str,
    source_kind: UpdateSourceKind,
    feed_url: &str,
    allow_loopback: bool,
    is_manual: bool,
    tx: &Sender<UpdaterStatusSnapshot>,
) -> Result<(), String> {
    let ua = format!("Manikin/{current_version}");
    let accept_header = match source_kind {
        UpdateSourceKind::GitHubReleases => Some("application/vnd.github+json"),
        UpdateSourceKind::StaticManifest => Some("application/json"),
    };
    let manifest_bytes = http_get_bytes_with_progress(
        feed_url,
        &ua,
        accept_header,
        MANIFEST_TIMEOUT,
        Some(4 * 1024 * 1024),
        &mut |_, _| {},
    )
    .map_err(|e| e.to_string())?;

    let manifest = ManikinUpdaterCore::parse_release_payload(
        source_kind,
        &manifest_bytes,
        feed_url,
        allow_loopback,
    )
    .map_err(|e| e.to_string())?;

    let newer = ManikinUpdaterCore::is_newer_version(&manifest.version, current_version)
        .map_err(|e| e.to_string())?;
    if !newer {
        if is_manual {
            let _ = tx.send(UpdaterStatusSnapshot {
                state: UpdaterUiState::UpToDate,
                version: Some(current_version.to_owned()),
                download_percent: None,
                message: None,
            });
        }
        return Ok(());
    }

    let mut expected_sha256 = manifest.sha256.clone();
    if expected_sha256.as_deref().unwrap_or("").trim().is_empty() {
        if let Some(sums_url) = manifest.sha256_sums_url.as_deref() {
            let sums_bytes = http_get_bytes_with_progress(
                sums_url,
                &ua,
                None,
                MANIFEST_TIMEOUT,
                Some(1024 * 1024),
                &mut |_, _| {},
            )
            .map_err(|e| format!("Failed to fetch SHA256SUMS: {e}"))?;
            let sums_text = String::from_utf8_lossy(&sums_bytes);
            expected_sha256 =
                ManikinUpdaterCore::try_parse_sha256_from_sums_text(&sums_text, &manifest.asset_name);
        }
    }

    let Some(sha256) = expected_sha256.filter(|s| !s.trim().is_empty()) else {
        return Err("GitHub release manifest is missing a SHA-256 digest".into());
    };

    let _ = tx.send(UpdaterStatusSnapshot {
        state: UpdaterUiState::Downloading,
        version: Some(manifest.version.clone()),
        download_percent: Some(0),
        message: None,
    });

    let mut last_pct: u8 = 0;
    let ver_clone = manifest.version.clone();
    let expected_size = manifest.size;
    let archive_bytes = http_get_bytes_with_progress(
        &manifest.url,
        &ua,
        None,
        ARCHIVE_TIMEOUT,
        Some(MAX_ARCHIVE_BYTES),
        &mut |read_bytes, total_opt| {
            let denom = if expected_size > 0 {
                expected_size
            } else {
                total_opt.unwrap_or(0)
            };
            if denom > 0 {
                let pct = ((read_bytes.saturating_mul(100)) / denom).min(99) as u8;
                if pct > last_pct {
                    last_pct = pct;
                    let _ = tx.send(UpdaterStatusSnapshot {
                        state: UpdaterUiState::Downloading,
                        version: Some(ver_clone.clone()),
                        download_percent: Some(pct),
                        message: None,
                    });
                }
            }
        },
    )
    .map_err(|e| e.to_string())?;

    let _ = tx.send(UpdaterStatusSnapshot {
        state: UpdaterUiState::VerifyingSha256,
        version: Some(manifest.version.clone()),
        download_percent: Some(100),
        message: None,
    });

    ManikinUpdaterCore::verify_archive_bytes(&archive_bytes, manifest.size, &sha256)
        .map_err(|e| e.to_string())?;
    let payloads =
        ManikinUpdaterCore::extract_verified_payloads(&archive_bytes, &manifest.asset_name)
            .map_err(|e| e.to_string())?;
    ManikinUpdaterCore::stage_payloads(app_dir, &payloads).map_err(|e| e.to_string())?;

    let _ = tx.send(UpdaterStatusSnapshot {
        state: UpdaterUiState::ReadyToRestart,
        version: Some(manifest.version),
        download_percent: Some(100),
        message: None,
    });
    Ok(())
}

fn resolve_app_directory() -> PathBuf {
    std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(Path::to_path_buf))
        .unwrap_or_else(|| std::env::current_dir().unwrap_or_else(|_| PathBuf::from(".")))
}
