//! Dual-source auto-updater core for Manikin.
//!
//! By default (open-source build), targets `https://api.github.com/repos/rinchan-hoshino/manikin/releases/latest`
//! and enforces trusted GitHub release download origins. When compiled with
//! `MANIKIN_UPDATE_MANIFEST_URL` (and optional `MANIKIN_UPDATE_CHANNEL`), switches cleanly to a
//! generic static JSON manifest feed while reusing the exact same SemVer comparison, exact byte
//! length + SHA-256 verification, zip extraction, and atomic `.old`/`.new` binary swap pipeline.

use once_cell::sync::Lazy;
use regex::Regex;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::io::{Cursor, Read};
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};
use thiserror::Error;
use zip::ZipArchive;

#[derive(Debug, Error)]
pub enum UpdaterError {
    #[error("Invalid version string '{0}'")]
    InvalidVersion(String),
    #[error("Invalid GitHub release JSON: {0}")]
    InvalidJson(String),
    #[error("Skipping unsupported GitHub release: {0}")]
    SkippedRelease(String),
    #[error("Untrusted update asset URL: {0}")]
    UntrustedUrl(String),
    #[error("Missing required field or asset: {0}")]
    MissingData(String),
    #[error("Update verification failed: {0}")]
    VerificationFailed(String),
    #[error("Archive extraction failed: {0}")]
    Archive(String),
    #[error("I/O error during update staging/swap: {0}")]
    Io(#[from] std::io::Error),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum UpdateSourceKind {
    #[serde(rename = "github-releases")]
    GitHubReleases,
    #[serde(rename = "static-manifest")]
    StaticManifest,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct UpdateManifest {
    pub version: String,
    pub url: String,
    pub sha256: Option<String>,
    pub size: u64,
    pub asset_name: String,
    pub sha256_sums_url: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub notes: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ExtractedUpdatePayloads {
    pub main_exe_bytes: Vec<u8>,
    pub neko_mdl_bytes: Option<Vec<u8>>,
}

static HEX_SHA256_REGEX: Lazy<Regex> =
    Lazy::new(|| Regex::new(r"\b([0-9a-fA-F]{64})\b").expect("valid sha256 regex"));

/// Dual-source (GitHub Releases / compile-time static manifest) updater core.
pub struct ManikinUpdaterCore;

impl ManikinUpdaterCore {
    pub const GITHUB_REPOSITORY: &'static str = "rinchan-hoshino/manikin";
    pub const DEFAULT_RELEASE_API_URL: &'static str =
        "https://api.github.com/repos/rinchan-hoshino/manikin/releases/latest";
    pub const DEFAULT_GITHUB_CHANNEL: &'static str = "github";
    pub const DEFAULT_STATIC_MANIFEST_CHANNEL: &'static str = "mirror";

    /// Optional compile-time static JSON manifest URL (`MANIKIN_UPDATE_MANIFEST_URL`).
    /// Unset in default open-source builds.
    pub const COMPILED_UPDATE_MANIFEST_URL: Option<&'static str> =
        option_env!("MANIKIN_UPDATE_MANIFEST_URL");

    /// Optional compile-time channel label (`MANIKIN_UPDATE_CHANNEL`).
    /// Unset in default open-source builds.
    pub const COMPILED_UPDATE_CHANNEL: Option<&'static str> =
        option_env!("MANIKIN_UPDATE_CHANNEL");

    pub const ALLOWED_DOWNLOAD_ORIGIN_PREFIXES: &'static [&'static str] = &[
        "https://github.com/rinchan-hoshino/manikin/releases/download/",
        "https://objects.githubusercontent.com/",
    ];

    pub const DEFAULT_CHECK_INTERVAL_MS: u64 = 600_000; // 10 minutes
    pub const INITIAL_CHECK_DELAY_MS: u64 = 5_000; // 5 seconds
    pub const MIN_CHECK_INTERVAL_MS: u64 = 500;

    pub const MAIN_EXE_ARCHIVE_PATH: &'static str = "Manikin/Manikin.exe";
    pub const NEKO_MDL_ARCHIVE_PATH: &'static str = "Manikin/tools/nekomdl.exe";

    pub fn compiled_manifest_url() -> Option<&'static str> {
        Self::COMPILED_UPDATE_MANIFEST_URL
            .map(str::trim)
            .filter(|s| !s.is_empty())
    }

    pub fn compiled_channel() -> Option<&'static str> {
        Self::COMPILED_UPDATE_CHANNEL
            .map(str::trim)
            .filter(|s| !s.is_empty())
    }

    pub fn resolve_source_kind(manifest_url_override: Option<&str>) -> UpdateSourceKind {
        let has_override = manifest_url_override
            .map(str::trim)
            .is_some_and(|s| !s.is_empty());
        if has_override || Self::compiled_manifest_url().is_some() {
            UpdateSourceKind::StaticManifest
        } else {
            UpdateSourceKind::GitHubReleases
        }
    }

    pub fn resolve_update_channel(
        manifest_url_override: Option<&str>,
        channel_override: Option<&str>,
    ) -> String {
        if let Some(raw) = channel_override.map(str::trim).filter(|s| !s.is_empty()) {
            return raw.to_owned();
        }
        if let Some(compiled) = Self::compiled_channel() {
            return compiled.to_owned();
        }
        match Self::resolve_source_kind(manifest_url_override) {
            UpdateSourceKind::GitHubReleases => Self::DEFAULT_GITHUB_CHANNEL.to_owned(),
            UpdateSourceKind::StaticManifest => Self::DEFAULT_STATIC_MANIFEST_CHANNEL.to_owned(),
        }
    }

    pub fn resolve_release_api_url(env_override: Option<&str>) -> String {
        if let Some(raw) = env_override {
            let trimmed = raw.trim();
            if !trimmed.is_empty() {
                return trimmed.to_owned();
            }
        }
        if let Ok(env_val) = std::env::var("MANIKIN_UPDATE_RELEASE_URL") {
            let trimmed = env_val.trim();
            if !trimmed.is_empty() {
                return trimmed.to_owned();
            }
        }
        if let Some(compiled) = Self::compiled_manifest_url() {
            return compiled.to_owned();
        }
        Self::DEFAULT_RELEASE_API_URL.to_owned()
    }

    pub fn derive_https_origin_prefix(url: &str) -> Option<String> {
        let trimmed = url.trim();
        let rest = trimmed
            .strip_prefix("https://")
            .or_else(|| trimmed.strip_prefix("HTTPS://"))
            .or_else(|| {
                if trimmed.len() >= 8 && trimmed[..8].eq_ignore_ascii_case("https://") {
                    Some(&trimmed[8..])
                } else {
                    None
                }
            })?;
        let authority = rest.split('/').next()?.trim();
        if authority.is_empty() || authority.contains(char::is_whitespace) {
            return None;
        }
        Some(format!("https://{}/", authority.to_ascii_lowercase()))
    }

    pub fn resolve_allowed_download_origins(
        feed_url: &str,
        source_kind: UpdateSourceKind,
    ) -> Vec<String> {
        match source_kind {
            UpdateSourceKind::GitHubReleases => Self::ALLOWED_DOWNLOAD_ORIGIN_PREFIXES
                .iter()
                .map(|s| (*s).to_owned())
                .collect(),
            UpdateSourceKind::StaticManifest => Self::derive_https_origin_prefix(feed_url)
                .into_iter()
                .collect(),
        }
    }

    pub fn resolve_check_interval_ms(env_override: Option<&str>) -> u64 {
        let raw = env_override
            .map(ToOwned::to_owned)
            .or_else(|| std::env::var("MANIKIN_AUTO_UPDATE_INTERVAL_MS").ok());
        if let Some(s) = raw {
            if let Ok(parsed) = s.trim().parse::<u64>() {
                return parsed.max(Self::MIN_CHECK_INTERVAL_MS);
            }
        }
        Self::DEFAULT_CHECK_INTERVAL_MS
    }

    pub fn resolve_initial_delay_ms(interval_ms: u64) -> u64 {
        interval_ms.min(Self::INITIAL_CHECK_DELAY_MS)
    }

    pub fn resolve_allow_loopback(env_override: Option<&str>) -> bool {
        let raw = env_override
            .map(ToOwned::to_owned)
            .or_else(|| std::env::var("MANIKIN_UPDATE_ALLOW_LOOPBACK").ok());
        matches!(
            raw.as_deref().map(str::trim),
            Some("1") | Some("true") | Some("TRUE") | Some("True")
        )
    }

    pub const fn current_app_version() -> &'static str {
        env!("CARGO_PKG_VERSION")
    }

    pub fn parse_version_key(version: &str) -> Result<Vec<u32>, UpdaterError> {
        let trimmed = version.trim();
        if trimmed.is_empty() {
            return Err(UpdaterError::InvalidVersion(version.to_owned()));
        }

        let mut s = trimmed
            .strip_prefix('v')
            .or_else(|| trimmed.strip_prefix('V'))
            .unwrap_or(trimmed);

        if let Some(idx) = s.find('+') {
            s = &s[..idx];
        }
        if let Some(idx) = s.find('-') {
            s = &s[..idx];
        }
        if s.is_empty() {
            return Err(UpdaterError::InvalidVersion(version.to_owned()));
        }

        let mut nums = Vec::new();
        for part in s.split('.') {
            let val = part
                .parse::<u32>()
                .map_err(|_| UpdaterError::InvalidVersion(version.to_owned()))?;
            nums.push(val);
        }
        Ok(nums)
    }

    pub fn is_newer_version(remote: &str, current: &str) -> Result<bool, UpdaterError> {
        let r = Self::parse_version_key(remote)?;
        let c = Self::parse_version_key(current)?;
        let max_len = r.len().max(c.len());
        for i in 0..max_len {
            let rv = r.get(i).copied().unwrap_or(0);
            let cv = c.get(i).copied().unwrap_or(0);
            if rv != cv {
                return Ok(rv > cv);
            }
        }
        Ok(false)
    }

    pub fn is_allowed_download_url(url: &str, allow_loopback: bool) -> bool {
        let prefixes: Vec<String> = Self::ALLOWED_DOWNLOAD_ORIGIN_PREFIXES
            .iter()
            .map(|s| (*s).to_owned())
            .collect();
        Self::is_allowed_download_url_for_origins(url, &prefixes, allow_loopback)
    }

    pub fn is_allowed_download_url_for_origins(
        url: &str,
        allowed_origin_prefixes: &[String],
        allow_loopback: bool,
    ) -> bool {
        let trimmed = url.trim();
        if trimmed.is_empty() {
            return false;
        }
        let lower = trimmed.to_ascii_lowercase();
        for prefix in allowed_origin_prefixes {
            let p = prefix.trim().to_ascii_lowercase();
            if !p.is_empty() && lower.starts_with(&p) {
                return true;
            }
        }
        if allow_loopback
            && (lower.starts_with("http://127.0.0.1:") || lower.starts_with("http://localhost:"))
        {
            return true;
        }
        false
    }

    /// Unified parser dispatching to GitHub Releases API or static JSON manifest schema.
    pub fn parse_release_payload(
        source_kind: UpdateSourceKind,
        payload: &[u8],
        feed_url: &str,
        allow_loopback: bool,
    ) -> Result<UpdateManifest, UpdaterError> {
        match source_kind {
            UpdateSourceKind::GitHubReleases => {
                Self::parse_github_release_latest(payload, allow_loopback)
            }
            UpdateSourceKind::StaticManifest => {
                let allowed = Self::resolve_allowed_download_origins(feed_url, source_kind);
                Self::parse_static_manifest(payload, &allowed, allow_loopback)
            }
        }
    }

    /// Parses a static JSON release manifest (100% compatible with legacy `latest.json`
    /// fields `version`, `url`, `size`, `sha256`, plus optional aliases `tag_name`,
    /// `download_url`, `asset_url`, `asset_name`, `sha256_sums_url`, `notes`/`changelog`).
    pub fn parse_static_manifest(
        payload: &[u8],
        allowed_origin_prefixes: &[String],
        allow_loopback: bool,
    ) -> Result<UpdateManifest, UpdaterError> {
        let root: serde_json::Value = serde_json::from_slice(payload)
            .map_err(|e| UpdaterError::InvalidJson(e.to_string()))?;
        let obj = root
            .as_object()
            .ok_or_else(|| UpdaterError::InvalidJson("root must be a JSON object".into()))?;

        let raw_version = get_str_ci(obj, "version")
            .or_else(|| get_str_ci(obj, "tag_name"))
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .ok_or_else(|| UpdaterError::MissingData("version".into()))?;
        let normalized_version = raw_version
            .trim_start_matches(['v', 'V'])
            .trim()
            .to_owned();
        let _ = Self::parse_version_key(&normalized_version)?;

        let url = get_str_ci(obj, "url")
            .or_else(|| get_str_ci(obj, "download_url"))
            .or_else(|| get_str_ci(obj, "asset_url"))
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .ok_or_else(|| UpdaterError::MissingData("url".into()))?
            .to_owned();

        if !Self::is_allowed_download_url_for_origins(&url, allowed_origin_prefixes, allow_loopback)
        {
            return Err(UpdaterError::UntrustedUrl(url));
        }

        let size = get_u64_ci(obj, "size")
            .filter(|&sz| sz > 0)
            .ok_or_else(|| UpdaterError::MissingData("valid positive size".into()))?;

        let sha256 = if let Some(raw_sha) = get_str_ci(obj, "sha256").map(str::trim) {
            if raw_sha.is_empty() {
                None
            } else {
                let stripped = if raw_sha.len() >= 7 && raw_sha[..7].eq_ignore_ascii_case("sha256:")
                {
                    raw_sha[7..].trim()
                } else {
                    raw_sha
                };
                let norm = stripped.to_ascii_lowercase();
                if norm.len() != 64 || !norm.bytes().all(|b| b.is_ascii_hexdigit()) {
                    return Err(UpdaterError::VerificationFailed(
                        "invalid SHA-256 digest in static manifest (expected 64 hex characters)"
                            .into(),
                    ));
                }
                Some(norm)
            }
        } else {
            None
        };

        let sha256_sums_url = get_str_ci(obj, "sha256_sums_url")
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .and_then(|sums| {
                if Self::is_allowed_download_url_for_origins(
                    sums,
                    allowed_origin_prefixes,
                    allow_loopback,
                ) {
                    Some(sums.to_owned())
                } else {
                    None
                }
            });

        let asset_name = get_str_ci(obj, "asset_name")
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(ToOwned::to_owned)
            .or_else(|| derive_filename_from_url(&url))
            .unwrap_or_else(|| "Manikin.zip".to_owned());

        let notes = get_str_ci(obj, "notes")
            .or_else(|| get_str_ci(obj, "changelog"))
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(ToOwned::to_owned);

        Ok(UpdateManifest {
            version: normalized_version,
            url,
            sha256,
            size,
            asset_name,
            sha256_sums_url,
            notes,
        })
    }

    pub fn parse_github_release_latest(
        payload: &[u8],
        allow_loopback: bool,
    ) -> Result<UpdateManifest, UpdaterError> {
        let root: serde_json::Value = serde_json::from_slice(payload)
            .map_err(|e| UpdaterError::InvalidJson(e.to_string()))?;
        let obj = root
            .as_object()
            .ok_or_else(|| UpdaterError::InvalidJson("root must be a JSON object".into()))?;

        if get_bool_ci(obj, "draft") == Some(true) {
            return Err(UpdaterError::SkippedRelease(
                "draft GitHub release".into(),
            ));
        }
        if get_bool_ci(obj, "prerelease") == Some(true) {
            return Err(UpdaterError::SkippedRelease(
                "prerelease GitHub release".into(),
            ));
        }

        let raw_tag = get_str_ci(obj, "tag_name")
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .ok_or_else(|| UpdaterError::MissingData("tag_name".into()))?;
        let normalized_version = raw_tag
            .trim_start_matches(['v', 'V'])
            .trim()
            .to_owned();
        let _ = Self::parse_version_key(&normalized_version)?;

        let assets = get_val_ci(obj, "assets")
            .and_then(|v| v.as_array())
            .ok_or_else(|| UpdaterError::MissingData("assets array".into()))?;

        let mut best_url: Option<String> = None;
        let mut best_asset_name: Option<String> = None;
        let mut best_size: u64 = 0;
        let mut best_digest: Option<String> = None;
        let mut best_priority: i32 = -1;
        let mut sums_url: Option<String> = None;

        for asset_val in assets {
            let Some(asset) = asset_val.as_object() else {
                continue;
            };
            let Some(name) = get_str_ci(asset, "name").map(str::trim).filter(|s| !s.is_empty()) else {
                continue;
            };
            let Some(dl_url) = get_str_ci(asset, "browser_download_url")
                .map(str::trim)
                .filter(|s| !s.is_empty())
            else {
                continue;
            };

            let lower_name = name.to_ascii_lowercase();
            if lower_name == "sha256sums.txt"
                || lower_name.ends_with(".sha256")
                || lower_name.ends_with(".sha256.txt")
            {
                if Self::is_allowed_download_url(dl_url, allow_loopback) && sums_url.is_none() {
                    sums_url = Some(dl_url.to_owned());
                }
                continue;
            }

            let priority = score_release_asset(name);
            if priority <= best_priority {
                continue;
            }

            let Some(asset_size) = get_u64_ci(asset, "size").filter(|&sz| sz > 0) else {
                continue;
            };

            best_priority = priority;
            best_asset_name = Some(name.to_owned());
            best_url = Some(dl_url.to_owned());
            best_size = asset_size;
            best_digest = try_read_asset_digest_sha256(asset);
        }

        let (Some(url), Some(asset_name)) = (best_url, best_asset_name) else {
            return Err(UpdaterError::MissingData(
                "GitHub release does not contain a valid Manikin .zip/.exe asset".into(),
            ));
        };
        if best_size == 0 {
            return Err(UpdaterError::MissingData("valid positive asset size".into()));
        }

        if !Self::is_allowed_download_url(&url, allow_loopback) {
            return Err(UpdaterError::UntrustedUrl(url));
        }

        if best_digest.is_none() {
            if let Some(body) = get_str_ci(obj, "body") {
                best_digest = Self::try_parse_sha256_from_sums_text(body, &asset_name);
            }
        }

        Ok(UpdateManifest {
            version: normalized_version,
            url,
            sha256: best_digest,
            size: best_size,
            asset_name,
            sha256_sums_url: sums_url,
            notes: get_str_ci(obj, "body")
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(ToOwned::to_owned),
        })
    }

    pub fn try_parse_sha256_from_sums_text(content: &str, asset_name: &str) -> Option<String> {
        if content.trim().is_empty() {
            return None;
        }
        let target_name = Path::new(asset_name)
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("")
            .trim()
            .to_ascii_lowercase();

        let mut fallback_single: Option<String> = None;
        let mut total_hashes = 0usize;

        for line in content.lines() {
            let Some(caps) = HEX_SHA256_REGEX.captures(line) else {
                continue;
            };
            let hex = caps[1].to_ascii_lowercase();
            total_hashes += 1;
            if fallback_single.is_none() {
                fallback_single = Some(hex.clone());
            }
            if !target_name.is_empty() && line.to_ascii_lowercase().contains(&target_name) {
                return Some(hex);
            }
        }

        if total_hashes == 1 {
            fallback_single
        } else {
            None
        }
    }

    pub fn compute_sha256_hex(bytes: &[u8]) -> String {
        let digest = Sha256::digest(bytes);
        let mut out = String::with_capacity(64);
        for b in digest {
            use std::fmt::Write;
            let _ = write!(&mut out, "{b:02x}");
        }
        out
    }

    pub fn verify_archive_bytes(
        bytes: &[u8],
        expected_size: u64,
        expected_sha256: &str,
    ) -> Result<(), UpdaterError> {
        if expected_size == 0 {
            return Err(UpdaterError::VerificationFailed(
                "expected archive size must be > 0".into(),
            ));
        }
        if bytes.len() as u64 != expected_size {
            return Err(UpdaterError::VerificationFailed(format!(
                "size mismatch: got {} bytes, expected {} bytes",
                bytes.len(),
                expected_size
            )));
        }

        let expected_norm = expected_sha256.trim().to_ascii_lowercase();
        if expected_norm.len() != 64 || !expected_norm.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Err(UpdaterError::VerificationFailed(
                "invalid expected SHA-256 digest (expected 64 hex characters)".into(),
            ));
        }

        let actual = Self::compute_sha256_hex(bytes);
        if actual != expected_norm {
            return Err(UpdaterError::VerificationFailed(format!(
                "SHA-256 mismatch: got {actual}, expected {expected_norm}"
            )));
        }

        Ok(())
    }

    pub fn extract_verified_payloads(
        payload_bytes: &[u8],
        asset_name: &str,
    ) -> Result<ExtractedUpdatePayloads, UpdaterError> {
        if asset_name.to_ascii_lowercase().ends_with(".exe") {
            if payload_bytes.len() < 2 || &payload_bytes[..2] != b"MZ" {
                return Err(UpdaterError::Archive(
                    "standalone executable update payload is not a valid PE binary".into(),
                ));
            }
            return Ok(ExtractedUpdatePayloads {
                main_exe_bytes: payload_bytes.to_vec(),
                neko_mdl_bytes: None,
            });
        }

        let cursor = Cursor::new(payload_bytes);
        let mut archive =
            ZipArchive::new(cursor).map_err(|e| UpdaterError::Archive(e.to_string()))?;

        let mut main_exe: Option<Vec<u8>> = None;
        let mut neko_mdl: Option<Vec<u8>> = None;

        for i in 0..archive.len() {
            let mut entry = archive
                .by_index(i)
                .map_err(|e| UpdaterError::Archive(e.to_string()))?;
            let normalized = entry
                .name()
                .replace('\\', "/")
                .trim_start_matches('/')
                .to_owned();

            if normalized.eq_ignore_ascii_case(Self::MAIN_EXE_ARCHIVE_PATH)
                || normalized.eq_ignore_ascii_case("Manikin.exe")
            {
                let mut buf = Vec::with_capacity(entry.size() as usize);
                entry.read_to_end(&mut buf)?;
                main_exe = Some(buf);
            } else if normalized.eq_ignore_ascii_case(Self::NEKO_MDL_ARCHIVE_PATH)
                || normalized.eq_ignore_ascii_case("tools/nekomdl.exe")
            {
                let mut buf = Vec::with_capacity(entry.size() as usize);
                entry.read_to_end(&mut buf)?;
                neko_mdl = Some(buf);
            }
        }

        let main_exe_bytes = main_exe.filter(|b| !b.is_empty()).ok_or_else(|| {
            UpdaterError::Archive(format!(
                "update archive is missing required payload '{}'",
                Self::MAIN_EXE_ARCHIVE_PATH
            ))
        })?;

        Ok(ExtractedUpdatePayloads {
            main_exe_bytes,
            neko_mdl_bytes: neko_mdl.filter(|b| !b.is_empty()),
        })
    }

    pub fn stage_payloads(
        app_dir: &Path,
        payloads: &ExtractedUpdatePayloads,
    ) -> Result<(), UpdaterError> {
        std::fs::create_dir_all(app_dir)?;
        let main_new = app_dir.join("Manikin.exe.new");
        write_bytes_atomic(&main_new, &payloads.main_exe_bytes)?;

        let neko_new = app_dir.join("tools").join("nekomdl.exe.new");
        if let Some(neko_bytes) = payloads.neko_mdl_bytes.as_deref().filter(|b| !b.is_empty()) {
            std::fs::create_dir_all(app_dir.join("tools"))?;
            write_bytes_atomic(&neko_new, neko_bytes)?;
        } else if neko_new.exists() {
            let _ = std::fs::remove_file(&neko_new);
        }
        Ok(())
    }

    pub fn apply_staged_update(app_dir: &Path) -> Result<bool, UpdaterError> {
        let main_exe = app_dir.join("Manikin.exe");
        let main_old = app_dir.join("Manikin.exe.old");
        let main_new = app_dir.join("Manikin.exe.new");
        if !main_new.exists() {
            return Ok(false);
        }

        let neko_exe = app_dir.join("tools").join("nekomdl.exe");
        let neko_old = app_dir.join("tools").join("nekomdl.exe.old");
        let neko_new = app_dir.join("tools").join("nekomdl.exe.new");
        let has_neko_update = neko_new.exists();

        let mut main_moved_to_old = false;
        let mut main_moved_to_live = false;
        let mut neko_moved_to_old = false;

        let result: std::io::Result<()> = (|| {
            if main_old.exists() {
                std::fs::remove_file(&main_old)?;
            }
            if main_exe.exists() {
                std::fs::rename(&main_exe, &main_old)?;
                main_moved_to_old = true;
            }
            std::fs::rename(&main_new, &main_exe)?;
            main_moved_to_live = true;

            if has_neko_update {
                if let Some(dir) = neko_exe.parent() {
                    std::fs::create_dir_all(dir)?;
                }
                if neko_old.exists() {
                    std::fs::remove_file(&neko_old)?;
                }
                if neko_exe.exists() {
                    std::fs::rename(&neko_exe, &neko_old)?;
                    neko_moved_to_old = true;
                }
                std::fs::rename(&neko_new, &neko_exe)?;
            }
            Ok(())
        })();

        if let Err(err) = result {
            if neko_moved_to_old {
                if neko_exe.exists() && !neko_new.exists() {
                    let _ = std::fs::rename(&neko_exe, &neko_new);
                }
                if neko_old.exists() {
                    let _ = std::fs::rename(&neko_old, &neko_exe);
                }
            }
            if main_moved_to_live && main_exe.exists() && !main_new.exists() {
                let _ = std::fs::rename(&main_exe, &main_new);
            }
            if main_moved_to_old && main_old.exists() {
                let _ = std::fs::rename(&main_old, &main_exe);
            }
            return Err(UpdaterError::Io(err));
        }

        Ok(true)
    }

    pub fn cleanup_staged_and_old_files(
        app_dir: &Path,
        max_retries: usize,
        retry_delay_ms: u64,
    ) {
        for p in [
            app_dir.join("Manikin.exe.new"),
            app_dir.join("tools").join("nekomdl.exe.new"),
        ] {
            if p.exists() {
                let _ = std::fs::remove_file(&p);
            }
        }

        let retries = max_retries.max(1);
        for p in [
            app_dir.join("Manikin.exe.old"),
            app_dir.join("tools").join("nekomdl.exe.old"),
        ] {
            if !p.exists() {
                continue;
            }
            for attempt in 0..retries {
                if !p.exists() {
                    break;
                }
                if std::fs::remove_file(&p).is_ok() {
                    break;
                }
                if attempt + 1 < retries && retry_delay_ms > 0 {
                    std::thread::sleep(Duration::from_millis(retry_delay_ms));
                }
            }
        }
    }
}

fn derive_filename_from_url(url: &str) -> Option<String> {
    let without_query = url.split(['?', '#']).next().unwrap_or(url);
    let last = without_query.rsplit('/').next()?.trim();
    if last.is_empty() || last.contains(':') {
        None
    } else {
        Some(last.to_owned())
    }
}

fn score_release_asset(asset_name: &str) -> i32 {
    if asset_name.eq_ignore_ascii_case("Manikin.zip") {
        return 100;
    }
    let lower = asset_name.to_ascii_lowercase();
    if lower.ends_with(".zip") && lower.contains("manikin") {
        return 80;
    }
    if asset_name.eq_ignore_ascii_case("Manikin.exe") {
        return 60;
    }
    if lower.ends_with(".zip") {
        return 40;
    }
    if lower.ends_with(".exe") {
        return 20;
    }
    -1
}

fn try_read_asset_digest_sha256(
    asset: &serde_json::Map<String, serde_json::Value>,
) -> Option<String> {
    let raw = get_str_ci(asset, "digest")?.trim();
    let stripped = if raw.len() >= 7 && raw[..7].eq_ignore_ascii_case("sha256:") {
        raw[7..].trim()
    } else {
        raw
    };
    let lower = stripped.to_ascii_lowercase();
    if lower.len() == 64 && lower.bytes().all(|b| b.is_ascii_hexdigit()) {
        Some(lower)
    } else {
        None
    }
}

fn get_val_ci<'a>(
    obj: &'a serde_json::Map<String, serde_json::Value>,
    key: &str,
) -> Option<&'a serde_json::Value> {
    obj.iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(key))
        .map(|(_, v)| v)
}

fn get_str_ci<'a>(
    obj: &'a serde_json::Map<String, serde_json::Value>,
    key: &str,
) -> Option<&'a str> {
    get_val_ci(obj, key)?.as_str()
}

fn get_bool_ci(obj: &serde_json::Map<String, serde_json::Value>, key: &str) -> Option<bool> {
    get_val_ci(obj, key)?.as_bool()
}

fn get_u64_ci(obj: &serde_json::Map<String, serde_json::Value>, key: &str) -> Option<u64> {
    get_val_ci(obj, key)?.as_u64()
}

static TMP_SEQ: AtomicU64 = AtomicU64::new(1);

fn write_bytes_atomic(target_path: &Path, bytes: &[u8]) -> std::io::Result<()> {
    if let Some(dir) = target_path.parent() {
        if !dir.as_os_str().is_empty() {
            std::fs::create_dir_all(dir)?;
        }
    }
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0);
    let seq = TMP_SEQ.fetch_add(1, Ordering::Relaxed);
    let tmp = target_path.with_extension(format!("tmp.{nanos:x}.{seq}"));
    std::fs::write(&tmp, bytes)?;
    #[cfg(target_os = "windows")]
    {
        if target_path.exists() {
            let _ = std::fs::remove_file(target_path);
        }
    }
    std::fs::rename(&tmp, target_path)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;
    use zip::write::SimpleFileOptions;
    use zip::ZipWriter;

    #[test]
    fn default_feed_and_origins_are_pure_github() {
        assert_eq!(
            ManikinUpdaterCore::DEFAULT_RELEASE_API_URL,
            "https://api.github.com/repos/rinchan-hoshino/manikin/releases/latest"
        );
        assert!(ManikinUpdaterCore::is_allowed_download_url(
            "https://github.com/rinchan-hoshino/manikin/releases/download/v1.0.0/Manikin.zip",
            false
        ));
        assert!(ManikinUpdaterCore::is_allowed_download_url(
            "https://objects.githubusercontent.com/github-production-release-asset/123",
            false
        ));
        assert!(!ManikinUpdaterCore::is_allowed_download_url(
            "https://example.com/Manikin.zip",
            false
        ));
        assert!(!ManikinUpdaterCore::is_allowed_download_url(
            "http://127.0.0.1:8080/Manikin.zip",
            false
        ));
        assert!(ManikinUpdaterCore::is_allowed_download_url(
            "http://127.0.0.1:8080/Manikin.zip",
            true
        ));
    }

    #[test]
    fn semver_comparison_handles_v_prefix_and_prerelease() {
        assert!(ManikinUpdaterCore::is_newer_version("v1.0.1", "1.0.0").unwrap());
        assert!(ManikinUpdaterCore::is_newer_version("1.1.0", "1.0.9").unwrap());
        assert!(!ManikinUpdaterCore::is_newer_version("1.0.0", "1.0.0").unwrap());
        assert!(!ManikinUpdaterCore::is_newer_version("0.15.9", "1.0.0").unwrap());
        assert!(ManikinUpdaterCore::is_newer_version("v1.2.0+build.1", "1.1.9-rc1").unwrap());
    }

    #[test]
    fn parses_github_release_and_verifies_sha256_and_zip_extraction() {
        let mut zip_buf = Vec::new();
        {
            let mut zw = ZipWriter::new(Cursor::new(&mut zip_buf));
            zw.start_file("Manikin/Manikin.exe", SimpleFileOptions::default())
                .unwrap();
            zw.write_all(b"MZ-fake-manikin-v1").unwrap();
            zw.start_file("Manikin/tools/nekomdl.exe", SimpleFileOptions::default())
                .unwrap();
            zw.write_all(b"MZ-fake-nekomdl").unwrap();
            zw.finish().unwrap();
        }
        let sha = ManikinUpdaterCore::compute_sha256_hex(&zip_buf);
        let release_json = format!(
            r#"{{
  "tag_name": "v1.0.1",
  "draft": false,
  "prerelease": false,
  "body": "Release notes\n{sha}  Manikin.zip\n",
  "assets": [
    {{
      "name": "SHA256SUMS.txt",
      "size": 90,
      "browser_download_url": "https://github.com/rinchan-hoshino/manikin/releases/download/v1.0.1/SHA256SUMS.txt"
    }},
    {{
      "name": "Manikin.zip",
      "size": {},
      "browser_download_url": "https://github.com/rinchan-hoshino/manikin/releases/download/v1.0.1/Manikin.zip"
    }}
  ]
}}"#,
            zip_buf.len()
        );

        let manifest =
            ManikinUpdaterCore::parse_github_release_latest(release_json.as_bytes(), false).unwrap();
        assert_eq!(manifest.version, "1.0.1");
        assert_eq!(manifest.sha256.as_deref(), Some(sha.as_str()));
        assert_eq!(manifest.size, zip_buf.len() as u64);

        ManikinUpdaterCore::verify_archive_bytes(
            &zip_buf,
            manifest.size,
            manifest.sha256.as_deref().unwrap(),
        )
        .unwrap();

        let extracted =
            ManikinUpdaterCore::extract_verified_payloads(&zip_buf, &manifest.asset_name).unwrap();
        assert_eq!(extracted.main_exe_bytes, b"MZ-fake-manikin-v1");
        assert_eq!(
            extracted.neko_mdl_bytes.as_deref(),
            Some(&b"MZ-fake-nekomdl"[..])
        );

        let app_dir = std::env::temp_dir().join(format!(
            "manikin-updater-test-{}",
            TMP_SEQ.fetch_add(1, Ordering::Relaxed)
        ));
        std::fs::create_dir_all(&app_dir).unwrap();
        std::fs::write(app_dir.join("Manikin.exe"), b"MZ-old").unwrap();

        ManikinUpdaterCore::stage_payloads(&app_dir, &extracted).unwrap();
        assert!(ManikinUpdaterCore::apply_staged_update(&app_dir).unwrap());
        assert_eq!(
            std::fs::read(app_dir.join("Manikin.exe")).unwrap(),
            b"MZ-fake-manikin-v1"
        );
        assert_eq!(
            std::fs::read(app_dir.join("tools").join("nekomdl.exe")).unwrap(),
            b"MZ-fake-nekomdl"
        );
        ManikinUpdaterCore::cleanup_staged_and_old_files(&app_dir, 2, 1);
        assert!(!app_dir.join("Manikin.exe.old").exists());
        let _ = std::fs::remove_dir_all(&app_dir);
    }

    #[test]
    fn parses_static_manifest_compatible_with_legacy_latest_json() {
        let payload = b"fake-manikin-zip-content";
        let sha = ManikinUpdaterCore::compute_sha256_hex(payload);
        let feed_url = "https://updates.example.org/tools/manikin/latest.json";
        let json = format!(
            r#"{{
  "version": "v1.0.2",
  "url": "https://updates.example.org/tools/manikin/Manikin-1.0.2.zip",
  "size": {},
  "sha256": "{sha}"
}}"#,
            payload.len()
        );

        let manifest = ManikinUpdaterCore::parse_release_payload(
            UpdateSourceKind::StaticManifest,
            json.as_bytes(),
            feed_url,
            false,
        )
        .unwrap();
        assert_eq!(manifest.version, "1.0.2");
        assert_eq!(
            manifest.url,
            "https://updates.example.org/tools/manikin/Manikin-1.0.2.zip"
        );
        assert_eq!(manifest.size, payload.len() as u64);
        assert_eq!(manifest.sha256.as_deref(), Some(sha.as_str()));
        assert_eq!(manifest.asset_name, "Manikin-1.0.2.zip");

        ManikinUpdaterCore::verify_archive_bytes(payload, manifest.size, &sha).unwrap();
    }

    #[test]
    fn static_manifest_supports_alias_fields_and_rejects_invalid_or_untrusted_inputs() {
        let sha = ManikinUpdaterCore::compute_sha256_hex(b"abc");
        let feed_url = "https://mirror.example.net/manikin/latest.json";
        let alias_json = format!(
            r#"{{
  "tag_name": "1.2.0",
  "download_url": "https://mirror.example.net/manikin/pkg.zip?v=1",
  "size": 3,
  "sha256": "sha256:{sha}",
  "changelog": "Bug fixes"
}}"#
        );
        let m = ManikinUpdaterCore::parse_release_payload(
            UpdateSourceKind::StaticManifest,
            alias_json.as_bytes(),
            feed_url,
            false,
        )
        .unwrap();
        assert_eq!(m.version, "1.2.0");
        assert_eq!(m.asset_name, "pkg.zip");
        assert_eq!(m.notes.as_deref(), Some("Bug fixes"));

        // Untrusted cross-origin download URL must be rejected.
        let untrusted_json = format!(
            r#"{{"version":"1.2.0","url":"https://evil.example.com/Manikin.zip","size":3,"sha256":"{sha}"}}"#
        );
        assert!(matches!(
            ManikinUpdaterCore::parse_release_payload(
                UpdateSourceKind::StaticManifest,
                untrusted_json.as_bytes(),
                feed_url,
                false,
            ),
            Err(UpdaterError::UntrustedUrl(_))
        ));

        // Missing version / url / size must return MissingData.
        assert!(matches!(
            ManikinUpdaterCore::parse_release_payload(
                UpdateSourceKind::StaticManifest,
                br#"{"url":"https://mirror.example.net/Manikin.zip","size":3}"#,
                feed_url,
                false,
            ),
            Err(UpdaterError::MissingData(_))
        ));
        assert!(matches!(
            ManikinUpdaterCore::parse_release_payload(
                UpdateSourceKind::StaticManifest,
                br#"{"version":"1.2.0","size":3}"#,
                feed_url,
                false,
            ),
            Err(UpdaterError::MissingData(_))
        ));
        assert!(matches!(
            ManikinUpdaterCore::parse_release_payload(
                UpdateSourceKind::StaticManifest,
                br#"{"version":"1.2.0","url":"https://mirror.example.net/Manikin.zip"}"#,
                feed_url,
                false,
            ),
            Err(UpdaterError::MissingData(_))
        ));

        // Malformed SHA-256 in manifest must fail immediately.
        assert!(matches!(
            ManikinUpdaterCore::parse_release_payload(
                UpdateSourceKind::StaticManifest,
                br#"{"version":"1.2.0","url":"https://mirror.example.net/Manikin.zip","size":3,"sha256":"not-a-hash"}"#,
                feed_url,
                false,
            ),
            Err(UpdaterError::VerificationFailed(_))
        ));

        // Wrong SHA-256 or wrong size during verification must fail.
        let wrong_sha = "0".repeat(64);
        assert!(matches!(
            ManikinUpdaterCore::verify_archive_bytes(b"abc", 3, &wrong_sha),
            Err(UpdaterError::VerificationFailed(_))
        ));
        assert!(matches!(
            ManikinUpdaterCore::verify_archive_bytes(b"abc", 4, &sha),
            Err(UpdaterError::VerificationFailed(_))
        ));
    }

    #[test]
    fn compile_time_channel_resolution_and_open_source_purity() {
        assert_eq!(
            ManikinUpdaterCore::resolve_source_kind(Some("https://mirror.example.net/latest.json")),
            UpdateSourceKind::StaticManifest
        );
        assert_eq!(
            ManikinUpdaterCore::resolve_update_channel(
                Some("https://mirror.example.net/latest.json"),
                Some("mirror-cn"),
            ),
            "mirror-cn"
        );
        assert_eq!(
            ManikinUpdaterCore::resolve_update_channel(
                Some("https://mirror.example.net/latest.json"),
                None,
            ),
            "mirror"
        );
        if ManikinUpdaterCore::compiled_manifest_url().is_none() {
            assert_eq!(
                ManikinUpdaterCore::resolve_source_kind(None),
                UpdateSourceKind::GitHubReleases
            );
            assert_eq!(
                ManikinUpdaterCore::resolve_update_channel(None, None),
                "github"
            );
            assert!(
                !ManikinUpdaterCore::DEFAULT_RELEASE_API_URL
                    .to_ascii_lowercase()
                    .contains("acv")
            );
        }
    }
}
