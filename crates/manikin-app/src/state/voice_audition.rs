//! 8-Preset Cloud & Offline Voice Audition Player (`VoiceAuditionController`).
//!
//! - Lists `"none"` + all 8 curated [`VoicePresetId`] presets with 4-language localized names
//!   and descriptions from [`manikin_i18n`].
//! - Resolves preview `.wav` and full pack `.zip` files instantaneously offline from:
//!   1. Explicit `asset_dir_override` or `MANIKIN_VOICE_ASSET_DIR` environment variable
//!      (supporting both `<preset>__<survivor_name>__preview.wav` such as
//!      `soft_loli__zoey__preview.wav` and `<preset>__<codename>__preview.wav`),
//!   2. Local cache `%LocalAppData%\Manikin\VoiceCache\`,
//!   3. Background HTTPS download from the GitHub Releases asset URL in [`VoicePresetCatalog`].
//! - On Windows (`#[cfg(target_os = "windows")]`), plays and stops preview `.wav` bytes natively
//!   in-memory via Win32 `PlaySoundW` (`SND_MEMORY | SND_ASYNC | SND_NODEFAULT`), keeping the
//!   pinned audio buffer alive until stopped or replaced.

use crate::state::http::http_get_bytes;
use manikin_core::audio::custom_voice::{
    scan_custom_voice_folder, transcode_audio_file_to_l4d2_wav, CustomVoiceFolderScan,
};
use manikin_core::audio::voice_catalog::{CatalogPackEntry, VoicePresetCatalog};
use manikin_core::models::{SurvivorId, VoicePresetId};
use manikin_core::updater::ManikinUpdaterCore;
use manikin_i18n::{tr, ResolvedLanguage, TrKey};
use std::path::{Path, PathBuf};
use std::sync::mpsc::{self, Receiver, Sender};
use std::time::Duration;

/// Environment variable pointing to a local directory containing Stage 3 voice assets
/// (`<preset>__<survivor>__preview.wav` and `<preset>__<survivor>.zip`).
pub const ENV_VOICE_ASSET_DIR: &str = "MANIKIN_VOICE_ASSET_DIR";

const VOICE_FETCH_TIMEOUT: Duration = Duration::from_secs(60);
const MAX_PREVIEW_WAV_BYTES: u64 = 16 * 1024 * 1024;
const MAX_VOICE_PACK_ZIP_BYTES: u64 = 256 * 1024 * 1024;

/// Async scan status for a user-selected custom voice folder.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub enum CustomVoiceScanState {
    #[default]
    Idle,
    Scanning {
        dir: PathBuf,
        survivor: SurvivorId,
    },
    Ready(CustomVoiceFolderScan),
    Error {
        dir: PathBuf,
        survivor: SurvivorId,
        message: String,
    },
}

/// Playback & caching state for [`VoiceAuditionController`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum VoiceAuditionStatus {
    Idle,
    Downloading {
        preset: VoicePresetId,
        survivor: SurvivorId,
    },
    Playing {
        preset: VoicePresetId,
        survivor: SurvivorId,
        source_path: Option<PathBuf>,
    },
    Cached {
        preset: VoicePresetId,
        survivor: SurvivorId,
        path: PathBuf,
    },
    Error {
        preset: VoicePresetId,
        survivor: SurvivorId,
        message: String,
    },
}

/// Localized display descriptor for one voice preset option (`"none"` + 8 presets).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VoicePresetDisplayItem {
    pub id: VoicePresetId,
    pub display_name: String,
    pub description: String,
    pub preview_cached: bool,
    pub pack_cached: bool,
}

enum AuditionWorkerEvent {
    PreviewReady {
        request_id: u64,
        preset: VoicePresetId,
        survivor: SurvivorId,
        wav_bytes: Vec<u8>,
        cached_path: Option<PathBuf>,
    },
    PreviewFailed {
        request_id: u64,
        preset: VoicePresetId,
        survivor: SurvivorId,
        error: String,
    },
    PackReady {
        request_id: u64,
        preset: VoicePresetId,
        survivor: SurvivorId,
        pack_path: PathBuf,
    },
    PackFailed {
        request_id: u64,
        preset: VoicePresetId,
        survivor: SurvivorId,
        error: String,
    },
    CustomScanReady {
        request_id: u64,
        scan: CustomVoiceFolderScan,
    },
    CustomScanFailed {
        request_id: u64,
        dir: PathBuf,
        survivor: SurvivorId,
        error: String,
    },
    CustomSampleReady {
        request_id: u64,
        survivor: SurvivorId,
        wav_bytes: Vec<u8>,
        source_path: PathBuf,
    },
    CustomSampleFailed {
        request_id: u64,
        survivor: SurvivorId,
        error: String,
    },
}

/// Stateful controller managing voice preset listing, offline/cloud resolution,
/// local caching, and native Windows `PlaySoundW` audition playback.
pub struct VoiceAuditionController {
    cache_dir: PathBuf,
    asset_dir_override: Option<PathBuf>,
    allow_loopback: bool,
    status: VoiceAuditionStatus,
    custom_scan_state: CustomVoiceScanState,
    next_request_id: u64,
    active_request_id: u64,
    custom_scan_request_id: u64,
    custom_audition_cursor: usize,
    /// Pinned WAV buffer kept alive while `PlaySoundW(SND_MEMORY | SND_ASYNC)` is playing.
    playing_wav_buffer: Option<Box<[u8]>>,
    tx: Sender<AuditionWorkerEvent>,
    rx: Receiver<AuditionWorkerEvent>,
}

impl Default for VoiceAuditionController {
    fn default() -> Self {
        Self::new(None, None)
    }
}

impl VoiceAuditionController {
    pub fn new(cache_dir_override: Option<PathBuf>, asset_dir_override: Option<PathBuf>) -> Self {
        let cache_dir = cache_dir_override.unwrap_or_else(VoicePresetCatalog::default_cache_dir);
        let (tx, rx) = mpsc::channel();
        Self {
            cache_dir,
            asset_dir_override,
            allow_loopback: ManikinUpdaterCore::resolve_allow_loopback(None),
            status: VoiceAuditionStatus::Idle,
            custom_scan_state: CustomVoiceScanState::Idle,
            next_request_id: 1,
            active_request_id: 0,
            custom_scan_request_id: 0,
            custom_audition_cursor: 0,
            playing_wav_buffer: None,
            tx,
            rx,
        }
    }

    pub fn cache_dir(&self) -> &Path {
        &self.cache_dir
    }

    pub fn set_cache_dir(&mut self, dir: PathBuf) {
        self.cache_dir = dir;
    }

    pub fn set_asset_dir_override(&mut self, dir: Option<PathBuf>) {
        self.asset_dir_override = dir;
    }

    pub fn set_allow_loopback(&mut self, allow: bool) {
        self.allow_loopback = allow;
    }

    pub fn status(&self) -> &VoiceAuditionStatus {
        &self.status
    }

    pub fn is_playing(&self) -> bool {
        matches!(self.status, VoiceAuditionStatus::Playing { .. })
    }

    pub fn is_downloading(&self) -> bool {
        matches!(self.status, VoiceAuditionStatus::Downloading { .. })
    }

    pub fn custom_scan_state(&self) -> &CustomVoiceScanState {
        &self.custom_scan_state
    }

    pub fn is_scanning_custom_folder(&self) -> bool {
        matches!(self.custom_scan_state, CustomVoiceScanState::Scanning { .. })
    }

    /// Resets any cached custom voice folder scan state.
    pub fn clear_custom_scan(&mut self) {
        self.custom_scan_request_id = self.allocate_request_id();
        self.custom_scan_state = CustomVoiceScanState::Idle;
        self.custom_audition_cursor = 0;
    }

    /// Synchronously scans a custom voice folder and stores the result immediately (used by
    /// `--verify-ui` and unit tests).
    pub fn set_custom_scan_sync(&mut self, dir: &Path, survivor: SurvivorId) {
        self.custom_scan_request_id = self.allocate_request_id();
        self.custom_audition_cursor = 0;
        match scan_custom_voice_folder(dir, survivor) {
            Ok(scan) => {
                self.custom_scan_state = CustomVoiceScanState::Ready(scan);
            }
            Err(e) => {
                self.custom_scan_state = CustomVoiceScanState::Error {
                    dir: dir.to_path_buf(),
                    survivor,
                    message: e.to_string(),
                };
            }
        }
    }

    /// Starts an asynchronous scan of `dir` for `survivor`, updating [`Self::custom_scan_state`]
    /// on completion without blocking the UI thread.
    pub fn scan_custom_folder_async(&mut self, dir: PathBuf, survivor: SurvivorId) {
        match &self.custom_scan_state {
            CustomVoiceScanState::Scanning {
                dir: cur_dir,
                survivor: cur_surv,
            } if *cur_dir == dir && *cur_surv == survivor => return,
            CustomVoiceScanState::Ready(scan)
                if scan.root_dir == dir && scan.target_survivor == survivor =>
            {
                return;
            }
            _ => {}
        }

        let request_id = self.allocate_request_id();
        self.custom_scan_request_id = request_id;
        self.custom_audition_cursor = 0;
        self.custom_scan_state = CustomVoiceScanState::Scanning {
            dir: dir.clone(),
            survivor,
        };

        let tx = self.tx.clone();
        std::thread::spawn(move || match scan_custom_voice_folder(&dir, survivor) {
            Ok(scan) => {
                let _ = tx.send(AuditionWorkerEvent::CustomScanReady { request_id, scan });
            }
            Err(e) => {
                let _ = tx.send(AuditionWorkerEvent::CustomScanFailed {
                    request_id,
                    dir,
                    survivor,
                    error: e.to_string(),
                });
            }
        });
    }

    /// Auditions a sample audio file from a custom voice folder, cycling through matched entries
    /// and transcoding in a background thread to 44.1 kHz PCM16 Mono WAV for native playback.
    pub fn audition_custom_folder(&mut self, dir: PathBuf, survivor: SurvivorId) {
        let request_id = self.bump_request_id();
        let preselected_clip = match &self.custom_scan_state {
            CustomVoiceScanState::Ready(scan)
                if scan.root_dir == dir
                    && scan.target_survivor == survivor
                    && !scan.entries.is_empty() =>
            {
                let idx = self.custom_audition_cursor % scan.entries.len();
                self.custom_audition_cursor = self.custom_audition_cursor.wrapping_add(1);
                Some(scan.entries[idx].source_path.clone())
            }
            _ => None,
        };

        self.status = VoiceAuditionStatus::Downloading {
            preset: VoicePresetId::None,
            survivor,
        };

        let tx = self.tx.clone();
        std::thread::spawn(move || {
            let clip_path = match preselected_clip {
                Some(p) => p,
                None => match scan_custom_voice_folder(&dir, survivor) {
                    Ok(scan) => match scan.entries.first() {
                        Some(entry) => entry.source_path.clone(),
                        None => {
                            let _ = tx.send(AuditionWorkerEvent::CustomSampleFailed {
                                request_id,
                                survivor,
                                error: format!(
                                    "No supported audio files found in {}",
                                    dir.display()
                                ),
                            });
                            return;
                        }
                    },
                    Err(e) => {
                        let _ = tx.send(AuditionWorkerEvent::CustomSampleFailed {
                            request_id,
                            survivor,
                            error: e.to_string(),
                        });
                        return;
                    }
                },
            };

            match transcode_audio_file_to_l4d2_wav(&clip_path) {
                Ok(converted) => {
                    let _ = tx.send(AuditionWorkerEvent::CustomSampleReady {
                        request_id,
                        survivor,
                        wav_bytes: converted.wav_bytes,
                        source_path: clip_path,
                    });
                }
                Err(e) => {
                    let _ = tx.send(AuditionWorkerEvent::CustomSampleFailed {
                        request_id,
                        survivor,
                        error: e.to_string(),
                    });
                }
            }
        });
    }

    /// Returns the effective local offline asset directory (`asset_dir_override` or
    /// `MANIKIN_VOICE_ASSET_DIR`).
    pub fn effective_asset_dir(&self) -> Option<PathBuf> {
        if let Some(dir) = self
            .asset_dir_override
            .as_ref()
            .filter(|p| !p.as_os_str().is_empty())
        {
            return Some(dir.clone());
        }
        std::env::var(ENV_VOICE_ASSET_DIR)
            .ok()
            .map(|s| s.trim().to_owned())
            .filter(|s| !s.is_empty())
            .map(PathBuf::from)
    }

    /// Returns `"none"` + all 8 curated voice presets localized in `lang` with live cache status
    /// for `survivor`.
    pub fn list_presets_for_survivor(
        &self,
        lang: ResolvedLanguage,
        survivor: SurvivorId,
    ) -> Vec<VoicePresetDisplayItem> {
        VoicePresetId::ALL
            .iter()
            .copied()
            .map(|id| {
                let (name_key, desc_key) = preset_i18n_keys(id);
                let preview_cached = if id == VoicePresetId::None {
                    false
                } else {
                    self.resolve_local_preview_path(id, survivor).is_some()
                };
                let pack_cached = if id == VoicePresetId::None {
                    false
                } else {
                    self.resolve_local_pack_path(id, survivor).is_some()
                };
                VoicePresetDisplayItem {
                    id,
                    display_name: tr(lang, name_key).to_owned(),
                    description: tr(lang, desc_key).to_owned(),
                    preview_cached,
                    pack_cached,
                }
            })
            .collect()
    }

    /// Resolves an offline preview `.wav` path from `MANIKIN_VOICE_ASSET_DIR` (or explicit override)
    /// or from the local `%LocalAppData%\Manikin\VoiceCache\previews\` cache.
    pub fn resolve_local_preview_path(
        &self,
        preset: VoicePresetId,
        survivor: SurvivorId,
    ) -> Option<PathBuf> {
        if preset == VoicePresetId::None {
            return None;
        }
        let catalog = VoicePresetCatalog::embedded_catalog();
        let pack_entry = VoicePresetCatalog::find_pack(catalog, preset, survivor);

        if let Some(asset_dir) = self.effective_asset_dir() {
            for candidate in preview_candidate_filenames(preset, survivor, pack_entry) {
                for base in [asset_dir.as_path(), &asset_dir.join("previews")] {
                    let path = base.join(&candidate);
                    if path.is_file() {
                        return Some(path);
                    }
                }
            }
        }

        if let Some(entry) = pack_entry {
            let cached = VoicePresetCatalog::cached_preview_path(&self.cache_dir, entry);
            if cached.is_file() {
                return Some(cached);
            }
        }
        for candidate in preview_candidate_filenames(preset, survivor, pack_entry) {
            let cached = self.cache_dir.join("previews").join(&candidate);
            if cached.is_file() {
                return Some(cached);
            }
        }
        None
    }

    /// Resolves an offline full voice pack `.zip` path from `MANIKIN_VOICE_ASSET_DIR` (or explicit
    /// override) or from the local `%LocalAppData%\Manikin\VoiceCache\packs\` cache.
    pub fn resolve_local_pack_path(
        &self,
        preset: VoicePresetId,
        survivor: SurvivorId,
    ) -> Option<PathBuf> {
        if preset == VoicePresetId::None {
            return None;
        }
        let catalog = VoicePresetCatalog::embedded_catalog();
        let pack_entry = VoicePresetCatalog::find_pack(catalog, preset, survivor);

        if let Some(asset_dir) = self.effective_asset_dir() {
            for candidate in pack_candidate_filenames(preset, survivor, pack_entry) {
                for base in [asset_dir.as_path(), &asset_dir.join("packs")] {
                    let path = base.join(&candidate);
                    if path.is_file() {
                        return Some(path);
                    }
                }
            }
        }

        if let Some(entry) = pack_entry {
            let cached = VoicePresetCatalog::cached_pack_path(&self.cache_dir, entry);
            if cached.is_file() {
                return Some(cached);
            }
        }
        for candidate in pack_candidate_filenames(preset, survivor, pack_entry) {
            let cached = self.cache_dir.join("packs").join(&candidate);
            if cached.is_file() {
                return Some(cached);
            }
        }
        None
    }

    /// Plays the audition preview for `(preset, survivor)`.
    ///
    /// - If cached or present in `MANIKIN_VOICE_ASSET_DIR`, resolves and plays instantaneously!
    /// - Otherwise spawns a background fetch from the trusted GitHub Releases URL and plays
    ///   as soon as [`Self::poll`] receives the completed download.
    pub fn audition_preview(&mut self, preset: VoicePresetId, survivor: SurvivorId) {
        self.stop_playback();
        if preset == VoicePresetId::None {
            self.status = VoiceAuditionStatus::Idle;
            return;
        }

        if let Some(local_path) = self.resolve_local_preview_path(preset, survivor) {
            match std::fs::read(&local_path) {
                Ok(bytes) if is_valid_wav_header(&bytes) => {
                    self.start_playback_bytes(preset, survivor, bytes, Some(local_path));
                }
                Ok(_) => {
                    self.status = VoiceAuditionStatus::Error {
                        preset,
                        survivor,
                        message: format!(
                            "Invalid WAV preview header at {}",
                            local_path.display()
                        ),
                    };
                }
                Err(e) => {
                    self.status = VoiceAuditionStatus::Error {
                        preset,
                        survivor,
                        message: format!("Failed to read preview WAV: {e}"),
                    };
                }
            }
            return;
        }

        let catalog = VoicePresetCatalog::embedded_catalog();
        let Some(pack) = VoicePresetCatalog::find_pack(catalog, preset, survivor).cloned() else {
            self.status = VoiceAuditionStatus::Error {
                preset,
                survivor,
                message: format!(
                    "Voice preset '{}' for {} is not in the catalog",
                    preset.as_str(),
                    survivor.display_name()
                ),
            };
            return;
        };

        if !VoicePresetCatalog::is_trusted_voice_download_url(
            &pack.preview.download_url,
            self.allow_loopback,
        ) {
            self.status = VoiceAuditionStatus::Error {
                preset,
                survivor,
                message: format!("Untrusted preview URL: {}", pack.preview.download_url),
            };
            return;
        }

        let req_id = self.bump_request_id();
        self.status = VoiceAuditionStatus::Downloading { preset, survivor };
        let tx = self.tx.clone();
        let cache_dir = self.cache_dir.clone();
        let ua = format!("Manikin/{}", ManikinUpdaterCore::current_app_version());

        std::thread::spawn(move || {
            match http_get_bytes(
                &pack.preview.download_url,
                &ua,
                None,
                VOICE_FETCH_TIMEOUT,
                Some(MAX_PREVIEW_WAV_BYTES),
            ) {
                Ok(bytes) => {
                    if !is_valid_wav_header(&bytes) {
                        let _ = tx.send(AuditionWorkerEvent::PreviewFailed {
                            request_id: req_id,
                            preset,
                            survivor,
                            error: "Downloaded preview is not a valid RIFF/WAVE file".into(),
                        });
                        return;
                    }
                    let cached_path = if !pack.preview.sha256.trim().is_empty()
                        && pack.preview.size_bytes > 0
                    {
                        match VoicePresetCatalog::store_verified_preview(&cache_dir, &pack, &bytes)
                        {
                            Ok(p) => Some(p),
                            Err(e) => {
                                let _ = tx.send(AuditionWorkerEvent::PreviewFailed {
                                    request_id: req_id,
                                    preset,
                                    survivor,
                                    error: e.to_string(),
                                });
                                return;
                            }
                        }
                    } else {
                        let dest = VoicePresetCatalog::cached_preview_path(&cache_dir, &pack);
                        if let Some(parent) = dest.parent() {
                            let _ = std::fs::create_dir_all(parent);
                        }
                        std::fs::write(&dest, &bytes).ok().map(|()| dest)
                    };

                    let _ = tx.send(AuditionWorkerEvent::PreviewReady {
                        request_id: req_id,
                        preset,
                        survivor,
                        wav_bytes: bytes,
                        cached_path,
                    });
                }
                Err(e) => {
                    let _ = tx.send(AuditionWorkerEvent::PreviewFailed {
                        request_id: req_id,
                        preset,
                        survivor,
                        error: e.to_string(),
                    });
                }
            }
        });
    }

    /// Downloads and caches the full voice pack `.zip` for `(preset, survivor)` asynchronously.
    pub fn download_voice_pack_async(&mut self, preset: VoicePresetId, survivor: SurvivorId) {
        if preset == VoicePresetId::None {
            return;
        }
        if let Some(local_path) = self.resolve_local_pack_path(preset, survivor) {
            self.status = VoiceAuditionStatus::Cached {
                preset,
                survivor,
                path: local_path,
            };
            return;
        }

        let catalog = VoicePresetCatalog::embedded_catalog();
        let Some(pack) = VoicePresetCatalog::find_pack(catalog, preset, survivor).cloned() else {
            self.status = VoiceAuditionStatus::Error {
                preset,
                survivor,
                message: format!(
                    "Voice pack '{}' for {} is not in the catalog",
                    preset.as_str(),
                    survivor.display_name()
                ),
            };
            return;
        };

        if !VoicePresetCatalog::is_trusted_voice_download_url(
            &pack.download_url,
            self.allow_loopback,
        ) {
            self.status = VoiceAuditionStatus::Error {
                preset,
                survivor,
                message: format!("Untrusted voice pack URL: {}", pack.download_url),
            };
            return;
        }

        let req_id = self.bump_request_id();
        self.status = VoiceAuditionStatus::Downloading { preset, survivor };
        let tx = self.tx.clone();
        let cache_dir = self.cache_dir.clone();
        let ua = format!("Manikin/{}", ManikinUpdaterCore::current_app_version());

        std::thread::spawn(move || {
            match http_get_bytes(
                &pack.download_url,
                &ua,
                None,
                Duration::from_secs(180),
                Some(MAX_VOICE_PACK_ZIP_BYTES),
            ) {
                Ok(bytes) => {
                    let stored = if !pack.sha256.trim().is_empty() && pack.size_bytes > 0 {
                        VoicePresetCatalog::store_verified_pack(&cache_dir, &pack, &bytes)
                            .map_err(|e| e.to_string())
                    } else {
                        let dest = VoicePresetCatalog::cached_pack_path(&cache_dir, &pack);
                        if let Some(parent) = dest.parent() {
                            let _ = std::fs::create_dir_all(parent);
                        }
                        std::fs::write(&dest, &bytes)
                            .map(|()| dest)
                            .map_err(|e| e.to_string())
                    };
                    match stored {
                        Ok(pack_path) => {
                            let _ = tx.send(AuditionWorkerEvent::PackReady {
                                request_id: req_id,
                                preset,
                                survivor,
                                pack_path,
                            });
                        }
                        Err(error) => {
                            let _ = tx.send(AuditionWorkerEvent::PackFailed {
                                request_id: req_id,
                                preset,
                                survivor,
                                error,
                            });
                        }
                    }
                }
                Err(e) => {
                    let _ = tx.send(AuditionWorkerEvent::PackFailed {
                        request_id: req_id,
                        preset,
                        survivor,
                        error: e.to_string(),
                    });
                }
            }
        });
    }

    /// Stops any active audio playback and resets state to [`VoiceAuditionStatus::Idle`].
    pub fn stop_playback(&mut self) {
        self.active_request_id = self.bump_request_id();
        stop_native_sound();
        self.playing_wav_buffer = None;
        if matches!(
            self.status,
            VoiceAuditionStatus::Playing { .. } | VoiceAuditionStatus::Downloading { .. }
        ) {
            self.status = VoiceAuditionStatus::Idle;
        }
    }

    /// Polls background voice download events (call once per UI frame).
    /// Returns `true` if the audition state changed.
    pub fn poll(&mut self) -> bool {
        let mut changed = false;
        while let Ok(evt) = self.rx.try_recv() {
            match evt {
                AuditionWorkerEvent::PreviewReady {
                    request_id,
                    preset,
                    survivor,
                    wav_bytes,
                    cached_path,
                } => {
                    if request_id != self.active_request_id {
                        continue;
                    }
                    self.start_playback_bytes(preset, survivor, wav_bytes, cached_path);
                    changed = true;
                }
                AuditionWorkerEvent::PreviewFailed {
                    request_id,
                    preset,
                    survivor,
                    error,
                } => {
                    if request_id != self.active_request_id {
                        continue;
                    }
                    self.status = VoiceAuditionStatus::Error {
                        preset,
                        survivor,
                        message: error,
                    };
                    changed = true;
                }
                AuditionWorkerEvent::PackReady {
                    request_id,
                    preset,
                    survivor,
                    pack_path,
                } => {
                    if request_id != self.active_request_id {
                        continue;
                    }
                    self.status = VoiceAuditionStatus::Cached {
                        preset,
                        survivor,
                        path: pack_path,
                    };
                    changed = true;
                }
                AuditionWorkerEvent::PackFailed {
                    request_id,
                    preset,
                    survivor,
                    error,
                } => {
                    if request_id != self.active_request_id {
                        continue;
                    }
                    self.status = VoiceAuditionStatus::Error {
                        preset,
                        survivor,
                        message: error,
                    };
                    changed = true;
                }
                AuditionWorkerEvent::CustomScanReady { request_id, scan } => {
                    if request_id != self.custom_scan_request_id {
                        continue;
                    }
                    self.custom_scan_state = CustomVoiceScanState::Ready(scan);
                    changed = true;
                }
                AuditionWorkerEvent::CustomScanFailed {
                    request_id,
                    dir,
                    survivor,
                    error,
                } => {
                    if request_id != self.custom_scan_request_id {
                        continue;
                    }
                    self.custom_scan_state = CustomVoiceScanState::Error {
                        dir,
                        survivor,
                        message: error,
                    };
                    changed = true;
                }
                AuditionWorkerEvent::CustomSampleReady {
                    request_id,
                    survivor,
                    wav_bytes,
                    source_path,
                } => {
                    if request_id != self.active_request_id {
                        continue;
                    }
                    self.start_playback_bytes(
                        VoicePresetId::None,
                        survivor,
                        wav_bytes,
                        Some(source_path),
                    );
                    changed = true;
                }
                AuditionWorkerEvent::CustomSampleFailed {
                    request_id,
                    survivor,
                    error,
                } => {
                    if request_id != self.active_request_id {
                        continue;
                    }
                    self.status = VoiceAuditionStatus::Error {
                        preset: VoicePresetId::None,
                        survivor,
                        message: error,
                    };
                    changed = true;
                }
            }
        }
        changed
    }

    fn allocate_request_id(&mut self) -> u64 {
        let id = self.next_request_id;
        self.next_request_id = self.next_request_id.wrapping_add(1).max(1);
        id
    }

    fn bump_request_id(&mut self) -> u64 {
        let id = self.allocate_request_id();
        self.active_request_id = id;
        id
    }

    fn start_playback_bytes(
        &mut self,
        preset: VoicePresetId,
        survivor: SurvivorId,
        wav_bytes: Vec<u8>,
        source_path: Option<PathBuf>,
    ) {
        stop_native_sound();
        let boxed = wav_bytes.into_boxed_slice();
        let play_res = play_native_sound_memory(&boxed);
        match play_res {
            Ok(()) => {
                self.playing_wav_buffer = Some(boxed);
                self.status = VoiceAuditionStatus::Playing {
                    preset,
                    survivor,
                    source_path,
                };
            }
            Err(msg) => {
                self.playing_wav_buffer = None;
                self.status = VoiceAuditionStatus::Error {
                    preset,
                    survivor,
                    message: msg,
                };
            }
        }
    }
}

impl Drop for VoiceAuditionController {
    fn drop(&mut self) {
        stop_native_sound();
        self.playing_wav_buffer = None;
    }
}

/// Maps a [`VoicePresetId`] to its `(name_key, desc_key)` localization keys.
pub const fn preset_i18n_keys(preset: VoicePresetId) -> (TrKey, TrKey) {
    match preset {
        VoicePresetId::None => (TrKey::VoicePresetNoneName, TrKey::VoicePresetNoneDesc),
        VoicePresetId::SoftLoli => (
            TrKey::VoicePresetSoftLoliName,
            TrKey::VoicePresetSoftLoliDesc,
        ),
        VoicePresetId::GenkiGirl => (
            TrKey::VoicePresetGenkiGirlName,
            TrKey::VoicePresetGenkiGirlDesc,
        ),
        VoicePresetId::CoolGirl => (
            TrKey::VoicePresetCoolGirlName,
            TrKey::VoicePresetCoolGirlDesc,
        ),
        VoicePresetId::MatureSister => (
            TrKey::VoicePresetMatureSisterName,
            TrKey::VoicePresetMatureSisterDesc,
        ),
        VoicePresetId::BrightBoy => (
            TrKey::VoicePresetBrightBoyName,
            TrKey::VoicePresetBrightBoyDesc,
        ),
        VoicePresetId::FreshYouth => (
            TrKey::VoicePresetFreshYouthName,
            TrKey::VoicePresetFreshYouthDesc,
        ),
        VoicePresetId::CalmMale => (
            TrKey::VoicePresetCalmMaleName,
            TrKey::VoicePresetCalmMaleDesc,
        ),
        VoicePresetId::NeutralVoice => (
            TrKey::VoicePresetNeutralVoiceName,
            TrKey::VoicePresetNeutralVoiceDesc,
        ),
    }
}

fn preview_candidate_filenames(
    preset: VoicePresetId,
    survivor: SurvivorId,
    pack_entry: Option<&CatalogPackEntry>,
) -> Vec<String> {
    let p = preset.as_str();
    let display_lower = survivor.display_name().to_ascii_lowercase();
    let codename = survivor.codename();
    let mut out = Vec::with_capacity(4);
    out.push(format!("{p}__{display_lower}__preview.wav"));
    if codename != display_lower {
        out.push(format!("{p}__{codename}__preview.wav"));
    }
    if let Some(entry) = pack_entry {
        if !out
            .iter()
            .any(|s| s.eq_ignore_ascii_case(&entry.preview.file_name))
        {
            out.push(entry.preview.file_name.clone());
        }
    }
    out
}

fn pack_candidate_filenames(
    preset: VoicePresetId,
    survivor: SurvivorId,
    pack_entry: Option<&CatalogPackEntry>,
) -> Vec<String> {
    let p = preset.as_str();
    let display_lower = survivor.display_name().to_ascii_lowercase();
    let codename = survivor.codename();
    let mut out = Vec::with_capacity(4);
    out.push(format!("{p}__{display_lower}.zip"));
    if codename != display_lower {
        out.push(format!("{p}__{codename}.zip"));
    }
    if let Some(entry) = pack_entry {
        if !out.iter().any(|s| s.eq_ignore_ascii_case(&entry.file_name)) {
            out.push(entry.file_name.clone());
        }
    }
    out
}

fn is_valid_wav_header(bytes: &[u8]) -> bool {
    bytes.len() >= 12 && &bytes[0..4] == b"RIFF" && &bytes[8..12] == b"WAVE"
}

#[cfg(target_os = "windows")]
fn play_native_sound_memory(wav_bytes: &[u8]) -> Result<(), String> {
    use windows::core::PCWSTR;
    use windows::Win32::Media::Audio::{PlaySoundW, SND_ASYNC, SND_MEMORY, SND_NODEFAULT};

    let ok = unsafe {
        PlaySoundW(
            PCWSTR(wav_bytes.as_ptr() as *const u16),
            None,
            SND_MEMORY | SND_ASYNC | SND_NODEFAULT,
        )
        .as_bool()
    };
    if ok {
        Ok(())
    } else {
        Err("Win32 PlaySoundW failed to start WAV playback".into())
    }
}

#[cfg(not(target_os = "windows"))]
fn play_native_sound_memory(_wav_bytes: &[u8]) -> Result<(), String> {
    // Non-Windows platforms track playback state cleanly for cross-platform unit tests.
    Ok(())
}

#[cfg(target_os = "windows")]
fn stop_native_sound() {
    use windows::core::PCWSTR;
    use windows::Win32::Media::Audio::{PlaySoundW, SND_PURGE};

    unsafe {
        let _ = PlaySoundW(PCWSTR::null(), None, SND_PURGE);
    }
}

#[cfg(not(target_os = "windows"))]
fn stop_native_sound() {}
