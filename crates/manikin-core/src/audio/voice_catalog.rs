//! Registry, embedded offline catalog, GitHub Release download/verification helpers,
//! and `%LocalAppData%\Manikin\VoiceCache\` manager for Manikin's 8×8 survivor voice packs.

use crate::models::{SurvivorId, VoicePresetId};
use crate::profile::default_local_app_data_dir;
use crate::updater::ManikinUpdaterCore;
use once_cell::sync::Lazy;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use thiserror::Error;

const EMBEDDED_VOICE_CATALOG_JSON: &str = include_str!("../../assets/voice-catalog-v1.json");

#[derive(Debug, Error)]
pub enum VoiceCatalogError {
    #[error("Invalid voice catalog JSON: {0}")]
    InvalidJson(String),
    #[error("Invalid voice clip path: {0}")]
    InvalidClipPath(String),
    #[error("Untrusted voice asset URL: {0}")]
    UntrustedUrl(String),
    #[error("Voice asset integrity check failed: {0}")]
    IntegrityFailed(String),
    #[error("I/O error while accessing voice cache: {0}")]
    Io(#[from] std::io::Error),
}

/// Top-level `voice-catalog-v1.json` schema (compiled-in default & GitHub Release online feed).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VoiceCatalogDocument {
    pub schema_version: u32,
    pub catalog_id: String,
    pub release_tag: String,
    pub base_download_url: String,
    pub generated_at_utc: String,
    pub survivors: Vec<CatalogSurvivorInfo>,
    pub presets: Vec<CatalogPresetInfo>,
    pub packs: Vec<CatalogPackEntry>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogSurvivorInfo {
    /// Survivor codename (`teenangst`, `producer`, `gambler`, `mechanic`, `manager`, `coach`, `namvet`, `biker`).
    pub id: String,
    /// Actual L4D2 voice directory under `sound/player/survivor/voice/` (`teengirl` for Zoey!).
    pub voice_folder: String,
    pub display_name: String,
    pub source_group: String,
    pub clip_count: usize,
    #[serde(default)]
    pub preview_source_clips: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogPresetInfo {
    pub id: String,
    pub i18n_name_key: String,
    pub i18n_desc_key: String,
    #[serde(default)]
    pub display_names: BTreeMap<String, String>,
    #[serde(default)]
    pub descriptions: BTreeMap<String, String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogPreviewInfo {
    pub file_name: String,
    pub download_url: String,
    pub size_bytes: u64,
    pub sha256: String,
    pub duration_seconds: f64,
    #[serde(default)]
    pub source_clips: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogPackEntry {
    pub pack_id: String,
    pub preset_id: String,
    /// Survivor codename (`teenangst` for Zoey).
    pub survivor: String,
    /// L4D2 voice folder (`teengirl` for Zoey).
    pub voice_folder: String,
    pub file_name: String,
    pub download_url: String,
    pub size_bytes: u64,
    pub sha256: String,
    pub clip_count: usize,
    pub vdat_clip_count: usize,
    pub total_duration_seconds: f64,
    pub preview: CatalogPreviewInfo,
}

/// Embedded per-clip entry inside generated `voice_manifest.json`.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VoicePackClipEntry {
    pub relative_path: String,
    pub sample_rate: u32,
    pub duration_seconds: f64,
    pub has_vdat: bool,
    pub vdat_phoneme_count: usize,
    pub sha256: String,
}

/// Embedded `voice_manifest.json` written into voice VPKs.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VoicePackManifest {
    pub schema_version: u32,
    pub pack_id: String,
    pub preset_id: VoicePresetId,
    pub preset_display_name: String,
    pub version: String,
    pub target_survivor: SurvivorId,
    pub voice_folder: String,
    pub total_clip_count: usize,
    pub total_bytes: u64,
    pub pack_sha256: String,
    pub preview_clip_relative_path: Option<String>,
    pub preview_duration_seconds: f64,
    pub source_url: Option<String>,
    pub clips: Vec<VoicePackClipEntry>,
}

impl VoicePackManifest {
    pub const CURRENT_SCHEMA_VERSION: u32 = 1;
}

static EMBEDDED_CATALOG: Lazy<VoiceCatalogDocument> = Lazy::new(|| {
    serde_json::from_str(EMBEDDED_VOICE_CATALOG_JSON)
        .expect("embedded voice-catalog-v1.json must be valid JSON")
});

pub struct VoicePresetCatalog;

impl VoicePresetCatalog {
    pub const DEFAULT_CATALOG_DOWNLOAD_URL: &'static str =
        "https://github.com/rinchan-hoshino/manikin/releases/download/voice-packs-v1/voice-catalog-v1.json";

    /// Returns the compiled-in offline default `voice-catalog-v1.json` document.
    pub fn embedded_catalog() -> &'static VoiceCatalogDocument {
        &EMBEDDED_CATALOG
    }

    /// Parses a freshly fetched `voice-catalog-v1.json` from GitHub Releases and validates
    /// that all pack & preview URLs stay within trusted GitHub release origins.
    pub fn parse_catalog_json(
        json: &str,
        allow_loopback: bool,
    ) -> Result<VoiceCatalogDocument, VoiceCatalogError> {
        let doc: VoiceCatalogDocument =
            serde_json::from_str(json).map_err(|e| VoiceCatalogError::InvalidJson(e.to_string()))?;
        for pack in &doc.packs {
            if !Self::is_trusted_voice_download_url(&pack.download_url, allow_loopback) {
                return Err(VoiceCatalogError::UntrustedUrl(pack.download_url.clone()));
            }
            if !Self::is_trusted_voice_download_url(&pack.preview.download_url, allow_loopback) {
                return Err(VoiceCatalogError::UntrustedUrl(
                    pack.preview.download_url.clone(),
                ));
            }
        }
        Ok(doc)
    }

    pub fn is_trusted_voice_download_url(url: &str, allow_loopback: bool) -> bool {
        ManikinUpdaterCore::is_allowed_download_url(url, allow_loopback)
    }

    /// Returns the actual L4D2 voice directory under `sound/player/survivor/voice/` for `survivor`.
    /// Note: Zoey's model codename is `teenangst`, while her L4D2 voice folder is `teengirl`!
    pub const fn get_survivor_voice_folder(survivor: SurvivorId) -> &'static str {
        match survivor {
            SurvivorId::Zoey => "teengirl",
            SurvivorId::Rochelle => "producer",
            SurvivorId::Nick => "gambler",
            SurvivorId::Ellis => "mechanic",
            SurvivorId::Coach => "coach",
            SurvivorId::Bill => "namvet",
            SurvivorId::Francis => "biker",
            SurvivorId::Louis => "manager",
        }
    }

    pub fn get_survivor_voice_directory(survivor: SurvivorId) -> String {
        format!(
            "sound/player/survivor/voice/{}/",
            Self::get_survivor_voice_folder(survivor)
        )
    }

    /// Maps a clip filename (or relative subpath) into its canonical L4D2 VPK path
    /// (`sound/player/survivor/voice/<voiceFolder>/<clip>.wav`).
    pub fn map_clip_to_vpk_path(
        survivor: SurvivorId,
        clip_name_or_relative: &str,
    ) -> Result<String, VoiceCatalogError> {
        let trimmed = clip_name_or_relative.trim();
        if trimmed.is_empty() {
            return Err(VoiceCatalogError::InvalidClipPath(
                "Voice clip filename cannot be empty.".into(),
            ));
        }

        let mut norm = trimmed
            .replace('\\', "/")
            .trim_start_matches('/')
            .to_owned();
        let lower = norm.to_ascii_lowercase();
        if let Some(after) = lower.strip_prefix("sound/player/survivor/voice/") {
            let leaf = after
                .find('/')
                .map(|idx| &after[idx + 1..])
                .unwrap_or(after);
            norm = leaf.to_owned();
        } else if let Some(after) = lower.strip_prefix("player/survivor/voice/") {
            let leaf = after
                .find('/')
                .map(|idx| &after[idx + 1..])
                .unwrap_or(after);
            norm = leaf.to_owned();
        }

        if !norm.to_ascii_lowercase().ends_with(".wav") {
            norm.push_str(".wav");
        }

        Ok(format!(
            "{}{}",
            Self::get_survivor_voice_directory(survivor),
            norm.to_ascii_lowercase()
        ))
    }

    /// Looks up a `(preset, survivor)` pack entry in `catalog`.
    pub fn find_pack(
        catalog: &VoiceCatalogDocument,
        preset: VoicePresetId,
        survivor: SurvivorId,
    ) -> Option<&CatalogPackEntry> {
        if preset == VoicePresetId::None {
            return None;
        }
        let preset_str = preset.as_str();
        let surv_codename = survivor.codename();
        catalog.packs.iter().find(|p| {
            p.preset_id.eq_ignore_ascii_case(preset_str)
                && p.survivor.eq_ignore_ascii_case(surv_codename)
        })
    }

    /// Returns `%LocalAppData%\Manikin\VoiceCache` (or platform equivalent).
    pub fn default_cache_dir() -> PathBuf {
        default_local_app_data_dir()
            .join("Manikin")
            .join("VoiceCache")
    }

    pub fn cached_pack_path(cache_dir: &Path, pack: &CatalogPackEntry) -> PathBuf {
        cache_dir.join("packs").join(&pack.file_name)
    }

    pub fn cached_preview_path(cache_dir: &Path, pack: &CatalogPackEntry) -> PathBuf {
        cache_dir.join("previews").join(&pack.preview.file_name)
    }

    /// Strictly verifies exact byte length and SHA-256 hex digest.
    pub fn verify_bytes(
        bytes: &[u8],
        expected_size: u64,
        expected_sha256: &str,
    ) -> Result<(), VoiceCatalogError> {
        ManikinUpdaterCore::verify_archive_bytes(bytes, expected_size, expected_sha256)
            .map_err(|e| VoiceCatalogError::IntegrityFailed(e.to_string()))
    }

    /// Checks whether an already-cached file exists and passes exact byte length + SHA-256 verification.
    pub fn verify_cached_file(
        path: &Path,
        expected_size: u64,
        expected_sha256: &str,
    ) -> bool {
        let Ok(meta) = std::fs::metadata(path) else {
            return false;
        };
        if meta.len() != expected_size {
            return false;
        }
        let Ok(bytes) = std::fs::read(path) else {
            return false;
        };
        Self::verify_bytes(&bytes, expected_size, expected_sha256).is_ok()
    }

    /// Verifies downloaded `.zip` pack bytes against `pack.size_bytes` and `pack.sha256`,
    /// then stores it atomically in `<cache_dir>/packs/<file_name>`.
    pub fn store_verified_pack(
        cache_dir: &Path,
        pack: &CatalogPackEntry,
        bytes: &[u8],
    ) -> Result<PathBuf, VoiceCatalogError> {
        Self::verify_bytes(bytes, pack.size_bytes, &pack.sha256)?;
        let dest = Self::cached_pack_path(cache_dir, pack);
        write_file_atomic(&dest, bytes)?;
        Ok(dest)
    }

    /// Verifies downloaded preview `.wav` bytes against `pack.preview`, then stores it atomically
    /// in `<cache_dir>/previews/<file_name>`.
    pub fn store_verified_preview(
        cache_dir: &Path,
        pack: &CatalogPackEntry,
        bytes: &[u8],
    ) -> Result<PathBuf, VoiceCatalogError> {
        Self::verify_bytes(bytes, pack.preview.size_bytes, &pack.preview.sha256)?;
        let dest = Self::cached_preview_path(cache_dir, pack);
        write_file_atomic(&dest, bytes)?;
        Ok(dest)
    }

    pub fn compute_sha256_hex(data: &[u8]) -> String {
        ManikinUpdaterCore::compute_sha256_hex(data)
    }
}

fn write_file_atomic(dest: &Path, bytes: &[u8]) -> std::io::Result<()> {
    if let Some(dir) = dest.parent() {
        std::fs::create_dir_all(dir)?;
    }
    let tmp = dest.with_extension("tmp");
    std::fs::write(&tmp, bytes)?;
    #[cfg(target_os = "windows")]
    {
        if dest.exists() {
            let _ = std::fs::remove_file(dest);
        }
    }
    std::fs::rename(&tmp, dest)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn embedded_catalog_has_all_8x8_packs_and_zoey_teengirl_folder() {
        let cat = VoicePresetCatalog::embedded_catalog();
        assert_eq!(cat.schema_version, 1);
        assert_eq!(cat.survivors.len(), 8);
        assert_eq!(cat.presets.len(), 8);
        assert_eq!(cat.packs.len(), 64);

        let zoey_pack =
            VoicePresetCatalog::find_pack(cat, VoicePresetId::SoftLoli, SurvivorId::Zoey)
                .expect("soft_loli__teenangst exists");
        assert_eq!(zoey_pack.survivor, "teenangst");
        assert_eq!(zoey_pack.voice_folder, "teengirl");
        assert_eq!(
            VoicePresetCatalog::get_survivor_voice_folder(SurvivorId::Zoey),
            "teengirl"
        );
        assert_eq!(
            VoicePresetCatalog::map_clip_to_vpk_path(SurvivorId::Zoey, "Hurrah01.wav").unwrap(),
            "sound/player/survivor/voice/teengirl/hurrah01.wav"
        );
        assert!(VoicePresetCatalog::is_trusted_voice_download_url(
            &zoey_pack.download_url,
            false
        ));
        assert!(
            !EMBEDDED_VOICE_CATALOG_JSON.to_ascii_lowercase().contains("acv"),
            "embedded voice catalog must contain zero private domain references"
        );
        assert!(
            EMBEDDED_VOICE_CATALOG_JSON.contains("qwen3-tts-mlx-1.7b-icl"),
            "embedded voice catalog must reflect Stage 2 neural multi-speaker engine"
        );
        for pack in &cat.packs {
            assert_eq!(pack.clip_count, 60);
            assert!(VoicePresetCatalog::is_trusted_voice_download_url(
                &pack.download_url,
                false
            ));
            assert!(VoicePresetCatalog::is_trusted_voice_download_url(
                &pack.preview.download_url,
                false
            ));
        }
    }
}
