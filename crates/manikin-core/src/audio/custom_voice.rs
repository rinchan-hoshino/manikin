//! Custom local voice folder scanner and pure-Rust `symphonia` -> L4D2 44.1 kHz PCM16 Mono WAV
//! transcoder.
//!
//! - Zero external binary dependencies (no `ffmpeg`); uses pure-Rust `symphonia` (`mp3`, `ogg`,
//!   `vorbis`, `flac`, `pcm`, `wav`) for non-WAV formats and reuses [`WavVdatCodec`] for WAV
//!   parsing, `VDAT`/`cue ` preservation, mono downmix, and Lanczos-3 resampling.
//! - Matches files to L4D2 survivor voice paths (`sound/player/survivor/voice/<voice_folder>/...`)
//!   using deterministic rules:
//!   1. Standard relative paths (`sound/player/survivor/voice/<actor>/...`,
//!      `player/survivor/voice/<actor>/...`, or `<actor>/...`).
//!   2. Flat or mirrored subfolder audio files (`hurtminor01.wav`, `taunt02.ogg`, etc.).
//!   3. Deterministic extension priority `wav > flac > ogg > mp3`.
//!   4. Unmatched vanilla lines are omitted so L4D2 automatically falls back to original voices.
//!   5. Empty folders (0 valid audio files) return [`CustomVoiceError::NoSupportedAudioFiles`].

use std::collections::BTreeMap;
use std::io::Cursor;
use std::path::{Path, PathBuf};

use symphonia::core::audio::SampleBuffer;
use symphonia::core::codecs::{DecoderOptions, CODEC_TYPE_NULL};
use symphonia::core::errors::Error as SymphoniaError;
use symphonia::core::formats::FormatOptions;
use symphonia::core::io::MediaSourceStream;
use symphonia::core::meta::MetadataOptions;
use symphonia::core::probe::Hint;
use thiserror::Error;

use crate::audio::voice_catalog::VoicePresetCatalog;
use crate::audio::voice_pack_builder::{
    SurvivorVoicePackBuilder, VoiceClipInput, VoicePackBuildOptions, VoicePackBuildResult,
    VoicePackError,
};
use crate::audio::wav_vdat::{
    WavAudioFormat, WavConversionOptions, WavConversionResult, WavFileData, WavVdatCodec,
};
use crate::models::SurvivorId;

/// L4D2 target sample rate for custom voice folder transcoding.
pub const CUSTOM_VOICE_TARGET_SAMPLE_RATE: u32 = 44_100;

/// Supported source audio formats in deterministic priority order (`Wav > Flac > Ogg > Mp3`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum CustomAudioFormat {
    Wav = 0,
    Flac = 1,
    Ogg = 2,
    Mp3 = 3,
}

impl CustomAudioFormat {
    pub fn from_extension(ext: &str) -> Option<Self> {
        match ext.trim().to_ascii_lowercase().as_str() {
            "wav" => Some(Self::Wav),
            "flac" => Some(Self::Flac),
            "ogg" => Some(Self::Ogg),
            "mp3" => Some(Self::Mp3),
            _ => None,
        }
    }

    pub const fn ext(self) -> &'static str {
        match self {
            Self::Wav => "wav",
            Self::Flac => "flac",
            Self::Ogg => "ogg",
            Self::Mp3 => "mp3",
        }
    }
}

#[derive(Debug, Error)]
pub enum CustomVoiceError {
    #[error("Custom voice folder does not exist or is not a directory: {0}")]
    DirectoryNotFound(PathBuf),
    #[error("No supported audio files (.wav, .flac, .ogg, .mp3) found in folder: {0}")]
    NoSupportedAudioFiles(PathBuf),
    #[error("Failed to read audio file {path}: {source}")]
    Io {
        path: PathBuf,
        #[source]
        source: std::io::Error,
    },
    #[error("Failed to decode audio file {path}: {message}")]
    DecodeFailed { path: PathBuf, message: String },
    #[error("Failed to build voice pack: {0}")]
    PackBuild(#[from] VoicePackError),
}

/// One matched audio file resolved from a custom voice folder.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CustomVoiceScanEntry {
    pub source_path: PathBuf,
    /// Relative clip name under `sound/player/survivor/voice/<voice_folder>/` (always `.wav`).
    pub relative_clip_name: String,
    /// Canonical L4D2 VPK path (`sound/player/survivor/voice/<voice_folder>/<rel>.wav`).
    pub target_vpk_path: String,
    pub format: CustomAudioFormat,
}

/// Summary produced by [`scan_custom_voice_folder`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CustomVoiceFolderScan {
    pub root_dir: PathBuf,
    pub target_survivor: SurvivorId,
    pub voice_folder: String,
    pub entries: Vec<CustomVoiceScanEntry>,
    pub wav_count: usize,
    pub flac_count: usize,
    pub ogg_count: usize,
    pub mp3_count: usize,
    pub ignored_file_count: usize,
    pub duplicate_override_count: usize,
    pub duplicate_notes: Vec<String>,
}

impl CustomVoiceFolderScan {
    /// Returns a compact format breakdown string such as `"WAV 100 / MP3 28"`.
    pub fn format_breakdown(&self) -> String {
        let mut parts = Vec::with_capacity(4);
        if self.wav_count > 0 {
            parts.push(format!("WAV {}", self.wav_count));
        }
        if self.flac_count > 0 {
            parts.push(format!("FLAC {}", self.flac_count));
        }
        if self.ogg_count > 0 {
            parts.push(format!("OGG {}", self.ogg_count));
        }
        if self.mp3_count > 0 {
            parts.push(format!("MP3 {}", self.mp3_count));
        }
        parts.join(" / ")
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum MatchRuleTier {
    /// Explicit standard path matching the target survivor's own voice folder / codename.
    StandardTargetSurvivor = 0,
    /// Explicit standard path matching another survivor folder (used when folder is a single-survivor mod).
    StandardOtherSurvivor = 1,
    /// Flat audio file or mirrored subfolder under root.
    FlatOrSubfolder = 2,
}

#[derive(Debug, Clone)]
struct ScanCandidate {
    source_path: PathBuf,
    relative_clip_name: String,
    target_vpk_path: String,
    format: CustomAudioFormat,
    rule_tier: MatchRuleTier,
    matched_actor_dir: Option<String>,
}

/// Scans `dir` recursively and maps all supported audio files (`.wav`, `.flac`, `.ogg`, `.mp3`)
/// onto L4D2 voice paths for `target_survivor`.
pub fn scan_custom_voice_folder(
    dir: &Path,
    target_survivor: SurvivorId,
) -> Result<CustomVoiceFolderScan, CustomVoiceError> {
    if !dir.is_dir() {
        return Err(CustomVoiceError::DirectoryNotFound(dir.to_path_buf()));
    }

    let voice_folder = VoicePresetCatalog::get_survivor_voice_folder(target_survivor);
    let voice_dir_prefix = VoicePresetCatalog::get_survivor_voice_directory(target_survivor);

    let mut raw_files = Vec::new();
    collect_files_recursive(dir, &mut raw_files)?;
    raw_files.sort();

    let mut ignored_file_count = 0usize;
    let mut candidates = Vec::new();

    for path in raw_files {
        let Some(ext) = path.extension().and_then(|e| e.to_str()) else {
            ignored_file_count += 1;
            continue;
        };
        let Some(format) = CustomAudioFormat::from_extension(ext) else {
            ignored_file_count += 1;
            continue;
        };
        let Ok(rel) = path.strip_prefix(dir) else {
            ignored_file_count += 1;
            continue;
        };
        let rel_norm = normalize_rel_path(rel);
        if rel_norm.is_empty() {
            ignored_file_count += 1;
            continue;
        }

        let Some((rule_tier, matched_actor_dir, rel_stem)) =
            classify_and_strip_rel_path(&rel_norm, target_survivor)
        else {
            ignored_file_count += 1;
            continue;
        };

        let relative_clip_name = format!("{rel_stem}.wav");
        let target_vpk_path = format!("{voice_dir_prefix}{relative_clip_name}");
        candidates.push(ScanCandidate {
            source_path: path,
            relative_clip_name,
            target_vpk_path,
            format,
            rule_tier,
            matched_actor_dir,
        });
    }

    // If the folder is a multi-survivor root containing explicit directories for the target
    // survivor AND other survivors, keep only the target survivor's clips so lines from other
    // survivors are never mixed in.
    let has_target_actor_match = candidates
        .iter()
        .any(|c| c.rule_tier == MatchRuleTier::StandardTargetSurvivor);
    if has_target_actor_match {
        candidates.retain(|c| c.rule_tier != MatchRuleTier::StandardOtherSurvivor);
    } else {
        // If multiple distinct non-target actor folders exist without any target actor folder,
        // keep all of them deterministically (resolved by priority below), or if only one actor
        // folder exists, its lines map cleanly onto target_survivor.
        let _ = candidates.iter().filter_map(|c| c.matched_actor_dir.as_deref()).count();
    }

    // Deterministic deduplication by target_vpk_path:
    // priority = (rule_tier, format [wav < flac < ogg < mp3], source_path)
    let mut winners: BTreeMap<String, ScanCandidate> = BTreeMap::new();
    let mut duplicate_override_count = 0usize;
    let mut duplicate_notes = Vec::new();

    for cand in candidates {
        let key = cand.target_vpk_path.clone();
        match winners.get(&key) {
            None => {
                winners.insert(key, cand);
            }
            Some(existing) => {
                duplicate_override_count += 1;
                let cand_rank = (cand.rule_tier, cand.format, &cand.source_path);
                let existing_rank = (existing.rule_tier, existing.format, &existing.source_path);
                if cand_rank < existing_rank {
                    duplicate_notes.push(format!(
                        "{}: chose {} ({}) over {} ({})",
                        cand.relative_clip_name,
                        cand.source_path.display(),
                        cand.format.ext(),
                        existing.source_path.display(),
                        existing.format.ext()
                    ));
                    winners.insert(key, cand);
                } else {
                    duplicate_notes.push(format!(
                        "{}: kept {} ({}) over {} ({})",
                        existing.relative_clip_name,
                        existing.source_path.display(),
                        existing.format.ext(),
                        cand.source_path.display(),
                        cand.format.ext()
                    ));
                }
            }
        }
    }

    let mut wav_count = 0usize;
    let mut flac_count = 0usize;
    let mut ogg_count = 0usize;
    let mut mp3_count = 0usize;
    let mut entries = Vec::with_capacity(winners.len());

    for (_, win) in winners {
        match win.format {
            CustomAudioFormat::Wav => wav_count += 1,
            CustomAudioFormat::Flac => flac_count += 1,
            CustomAudioFormat::Ogg => ogg_count += 1,
            CustomAudioFormat::Mp3 => mp3_count += 1,
        }
        entries.push(CustomVoiceScanEntry {
            source_path: win.source_path,
            relative_clip_name: win.relative_clip_name,
            target_vpk_path: win.target_vpk_path,
            format: win.format,
        });
    }

    Ok(CustomVoiceFolderScan {
        root_dir: dir.to_path_buf(),
        target_survivor,
        voice_folder: voice_folder.to_owned(),
        entries,
        wav_count,
        flac_count,
        ogg_count,
        mp3_count,
        ignored_file_count,
        duplicate_override_count,
        duplicate_notes,
    })
}

/// Transcodes a single local audio file (`.wav`, `.flac`, `.ogg`, `.mp3`) into an L4D2-compliant
/// `44100 Hz` 16-bit PCM Mono WAV.
///
/// - `.wav` files are parsed first via [`WavVdatCodec`] so Valve `VDAT` lip-sync chunks and `cue `
///   markers are preserved/scaled (or passed through bit-exact when already `44100 Hz` PCM16 Mono).
/// - `.flac`, `.ogg`, `.mp3` (and non-standard `.wav` containers) are decoded in pure Rust via
///   `symphonia`, mixed to mono, Lanczos-3 resampled to `44100 Hz`, peak-clamped, and encoded as
///   standard RIFF PCM16 Mono WAV.
pub fn transcode_audio_file_to_l4d2_wav(
    path: &Path,
) -> Result<WavConversionResult, CustomVoiceError> {
    let bytes = std::fs::read(path).map_err(|source| CustomVoiceError::Io {
        path: path.to_path_buf(),
        source,
    })?;
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())
        .unwrap_or_default();

    transcode_audio_bytes_to_l4d2_wav(&bytes, &ext, path)
}

/// Transcodes in-memory audio bytes with extension hint (`"wav"`, `"flac"`, `"ogg"`, `"mp3"`)
/// into an L4D2-compliant `44100 Hz` 16-bit PCM Mono WAV.
pub fn transcode_audio_bytes_to_l4d2_wav(
    bytes: &[u8],
    ext_hint: &str,
    source_path_for_err: &Path,
) -> Result<WavConversionResult, CustomVoiceError> {
    let ext_lower = ext_hint.trim().to_ascii_lowercase();

    // 1. WAV fast path: preserve VDAT & cue chunks via existing WavVdatCodec.
    if ext_lower == "wav" {
        if let Ok(parsed) = WavVdatCodec::parse(bytes) {
            if parsed.source_format == WavAudioFormat::Pcm
                && parsed.channels == 1
                && parsed.bits_per_sample == 16
                && parsed.sample_rate == CUSTOM_VOICE_TARGET_SAMPLE_RATE
            {
                if let Some((data_offset, data_size)) = find_wav_data_chunk_bounds(bytes) {
                    let phoneme_count = parsed
                        .vdat_chunk
                        .as_deref()
                        .map(WavVdatCodec::count_vdat_phonemes)
                        .unwrap_or(0);
                    let loop_start = parsed
                        .cue_points
                        .first()
                        .map(|c| c.sample_offset as i32)
                        .unwrap_or(-1);
                    return Ok(WavConversionResult {
                        wav_bytes: bytes.to_vec(),
                        sample_rate: parsed.sample_rate,
                        channels: 1,
                        bits_per_sample: 16,
                        sample_count: parsed.frame_count(),
                        data_chunk_offset: data_offset,
                        data_chunk_size: data_size,
                        preserved_vdat_chunk: parsed.vdat_chunk,
                        vdat_phoneme_count: phoneme_count,
                        loop_start_sample: loop_start,
                    });
                }
            }

            let conv_opts = WavConversionOptions {
                target_sample_rate: CUSTOM_VOICE_TARGET_SAMPLE_RATE,
                ..Default::default()
            };
            return Ok(WavVdatCodec::convert_for_l4d2(&parsed, &conv_opts));
        }
    }

    // 2. Pure-Rust symphonia decode -> peak safety limit -> WavVdatCodec Lanczos-3 mono 44.1 kHz.
    let decoded = decode_with_symphonia(bytes, &ext_lower, source_path_for_err)?;
    let conv_opts = WavConversionOptions {
        target_sample_rate: CUSTOM_VOICE_TARGET_SAMPLE_RATE,
        ..Default::default()
    };
    Ok(WavVdatCodec::convert_for_l4d2(&decoded, &conv_opts))
}

/// Scans `dir`, transcodes all matched audio files to `44100 Hz` PCM16 Mono WAV, and builds a full
/// L4D2 voice pack (including `sound/sound.cache` v5 and `voice_manifest.json`) through
/// [`SurvivorVoicePackBuilder`].
pub fn build_custom_voice_pack_from_folder(
    dir: &Path,
    target_survivor: SurvivorId,
    options: &VoicePackBuildOptions,
) -> Result<(CustomVoiceFolderScan, VoicePackBuildResult), CustomVoiceError> {
    let scan = scan_custom_voice_folder(dir, target_survivor)?;
    if scan.entries.is_empty() {
        return Err(CustomVoiceError::NoSupportedAudioFiles(dir.to_path_buf()));
    }

    let mut clips = Vec::with_capacity(scan.entries.len());
    for entry in &scan.entries {
        let converted = transcode_audio_file_to_l4d2_wav(&entry.source_path)?;
        clips.push(VoiceClipInput {
            clip_name: entry.relative_clip_name.clone(),
            replacement_wav_bytes: converted.wav_bytes,
            vanilla_reference_wav_bytes: None,
        });
    }

    let folder_label = dir
        .file_name()
        .and_then(|n| n.to_str())
        .filter(|s| !s.trim().is_empty())
        .unwrap_or("custom");

    let mut build_opts = options.clone();
    build_opts.fallback_sample_rate = CUSTOM_VOICE_TARGET_SAMPLE_RATE;
    build_opts.passthrough_compliant_wavs = true;

    let built = SurvivorVoicePackBuilder::build_custom_voice_vpk_entries(
        target_survivor,
        folder_label,
        &clips,
        &build_opts,
    )?;

    Ok((scan, built))
}

/// Decodes an audio stream with pure-Rust `symphonia` into normalized interleaved `f32` samples.
pub fn decode_with_symphonia(
    bytes: &[u8],
    ext_hint: &str,
    source_path_for_err: &Path,
) -> Result<WavFileData, CustomVoiceError> {
    let owned = bytes.to_vec();
    let mss = MediaSourceStream::new(Box::new(Cursor::new(owned)), Default::default());

    let mut hint = Hint::new();
    if !ext_hint.is_empty() {
        hint.with_extension(ext_hint);
    }

    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            mss,
            &FormatOptions::default(),
            &MetadataOptions::default(),
        )
        .map_err(|e| CustomVoiceError::DecodeFailed {
            path: source_path_for_err.to_path_buf(),
            message: format!("Failed to probe audio format: {e}"),
        })?;

    let mut format = probed.format;
    let track = format
        .tracks()
        .iter()
        .find(|t| t.codec_params.codec != CODEC_TYPE_NULL)
        .ok_or_else(|| CustomVoiceError::DecodeFailed {
            path: source_path_for_err.to_path_buf(),
            message: "No decodable audio track found.".to_owned(),
        })?;

    let track_id = track.id;
    let mut sample_rate = track.codec_params.sample_rate.unwrap_or(0);
    let mut channels = track
        .codec_params
        .channels
        .map(|c| c.count() as u16)
        .unwrap_or(0);

    let mut decoder = symphonia::default::get_codecs()
        .make(&track.codec_params, &DecoderOptions::default())
        .map_err(|e| CustomVoiceError::DecodeFailed {
            path: source_path_for_err.to_path_buf(),
            message: format!("Unsupported audio codec: {e}"),
        })?;

    let mut interleaved_samples: Vec<f32> = Vec::new();

    loop {
        let packet = match format.next_packet() {
            Ok(pkt) => pkt,
            Err(SymphoniaError::IoError(err))
                if err.kind() == std::io::ErrorKind::UnexpectedEof =>
            {
                break;
            }
            Err(SymphoniaError::ResetRequired) => {
                decoder.reset();
                continue;
            }
            Err(err) => {
                return Err(CustomVoiceError::DecodeFailed {
                    path: source_path_for_err.to_path_buf(),
                    message: format!("Audio packet read error: {err}"),
                });
            }
        };

        if packet.track_id() != track_id {
            continue;
        }

        match decoder.decode(&packet) {
            Ok(decoded_buf) => {
                let spec = *decoded_buf.spec();
                if sample_rate == 0 {
                    sample_rate = spec.rate;
                }
                if channels == 0 {
                    channels = spec.channels.count() as u16;
                }
                let frames = decoded_buf.capacity() as u64;
                if frames == 0 {
                    continue;
                }
                let mut sample_buf = SampleBuffer::<f32>::new(frames, spec);
                sample_buf.copy_interleaved_ref(decoded_buf);
                interleaved_samples.extend_from_slice(sample_buf.samples());
            }
            Err(SymphoniaError::DecodeError(_)) => {
                // Skip isolated corrupt frame and keep decoding remaining frames.
                continue;
            }
            Err(SymphoniaError::IoError(err))
                if err.kind() == std::io::ErrorKind::UnexpectedEof =>
            {
                break;
            }
            Err(err) => {
                return Err(CustomVoiceError::DecodeFailed {
                    path: source_path_for_err.to_path_buf(),
                    message: format!("Audio decode error: {err}"),
                });
            }
        }
    }

    if sample_rate == 0 || channels == 0 || interleaved_samples.is_empty() {
        return Err(CustomVoiceError::DecodeFailed {
            path: source_path_for_err.to_path_buf(),
            message: "Decoded audio stream contained no samples.".to_owned(),
        });
    }

    // Peak safety limiter to avoid hard digital clipping when converting float streams to PCM16.
    let max_abs = interleaved_samples
        .iter()
        .fold(0.0f32, |acc, &v| if v.is_finite() { acc.max(v.abs()) } else { acc });
    if max_abs > 1.0 {
        let scale = 0.98 / max_abs;
        for s in &mut interleaved_samples {
            *s = if s.is_finite() { *s * scale } else { 0.0 };
        }
    } else {
        for s in &mut interleaved_samples {
            if !s.is_finite() {
                *s = 0.0;
            }
        }
    }

    Ok(WavFileData {
        sample_rate,
        channels,
        bits_per_sample: 16,
        source_format: WavAudioFormat::Pcm,
        interleaved_samples,
        vdat_chunk: None,
        cue_points: Vec::new(),
    })
}

fn collect_files_recursive(dir: &Path, out: &mut Vec<PathBuf>) -> Result<(), CustomVoiceError> {
    let entries = std::fs::read_dir(dir).map_err(|source| CustomVoiceError::Io {
        path: dir.to_path_buf(),
        source,
    })?;
    for entry in entries {
        let entry = entry.map_err(|source| CustomVoiceError::Io {
            path: dir.to_path_buf(),
            source,
        })?;
        let name = entry.file_name();
        let name_str = name.to_string_lossy();
        if name_str.starts_with('.') || name_str.eq_ignore_ascii_case("__MACOSX") {
            continue;
        }
        let path = entry.path();
        if path.is_dir() {
            collect_files_recursive(&path, out)?;
        } else if path.is_file() {
            out.push(path);
        }
    }
    Ok(())
}

fn normalize_rel_path(rel: &Path) -> String {
    rel.to_string_lossy()
        .replace('\\', "/")
        .trim_start_matches('/')
        .to_ascii_lowercase()
}

fn strip_extension(rel_lower: &str) -> Option<&str> {
    let dot = rel_lower.rfind('.')?;
    let stem = &rel_lower[..dot];
    if stem.is_empty() || stem.ends_with('/') {
        None
    } else {
        Some(stem)
    }
}

fn is_known_survivor_actor_segment(seg: &str) -> Option<SurvivorId> {
    match seg {
        "teengirl" | "teenangst" | "zoey" => Some(SurvivorId::Zoey),
        "producer" | "rochelle" => Some(SurvivorId::Rochelle),
        "gambler" | "nick" => Some(SurvivorId::Nick),
        "mechanic" | "ellis" => Some(SurvivorId::Ellis),
        "coach" => Some(SurvivorId::Coach),
        "namvet" | "bill" => Some(SurvivorId::Bill),
        "biker" | "francis" => Some(SurvivorId::Francis),
        "manager" | "louis" => Some(SurvivorId::Louis),
        _ => None,
    }
}

fn classify_and_strip_rel_path(
    rel_lower: &str,
    target_survivor: SurvivorId,
) -> Option<(MatchRuleTier, Option<String>, String)> {
    let stem_full = strip_extension(rel_lower)?;

    // Rule 1a: `sound/player/survivor/voice/<actor>/<rest>`
    if let Some(after) = stem_full.strip_prefix("sound/player/survivor/voice/") {
        if let Some((actor, rest)) = after.split_once('/') {
            if !rest.is_empty() {
                let tier = if is_known_survivor_actor_segment(actor) == Some(target_survivor) {
                    MatchRuleTier::StandardTargetSurvivor
                } else {
                    MatchRuleTier::StandardOtherSurvivor
                };
                return Some((tier, Some(actor.to_owned()), rest.to_owned()));
            }
        }
    }

    // Rule 1b: `player/survivor/voice/<actor>/<rest>`
    if let Some(after) = stem_full.strip_prefix("player/survivor/voice/") {
        if let Some((actor, rest)) = after.split_once('/') {
            if !rest.is_empty() {
                let tier = if is_known_survivor_actor_segment(actor) == Some(target_survivor) {
                    MatchRuleTier::StandardTargetSurvivor
                } else {
                    MatchRuleTier::StandardOtherSurvivor
                };
                return Some((tier, Some(actor.to_owned()), rest.to_owned()));
            }
        }
    }

    // Rule 1c: `<actor>/<rest>` directly under selected folder
    if let Some((first, rest)) = stem_full.split_once('/') {
        if !rest.is_empty() {
            if let Some(actor_surv) = is_known_survivor_actor_segment(first) {
                let tier = if actor_surv == target_survivor {
                    MatchRuleTier::StandardTargetSurvivor
                } else {
                    MatchRuleTier::StandardOtherSurvivor
                };
                return Some((tier, Some(first.to_owned()), rest.to_owned()));
            }
        }
    }

    // Rule 2: Flat audio file or mirrored subfolder directly under selected folder
    Some((MatchRuleTier::FlatOrSubfolder, None, stem_full.to_owned()))
}

fn find_wav_data_chunk_bounds(wav_bytes: &[u8]) -> Option<(usize, usize)> {
    let mut offset = 12usize;
    while offset + 8 <= wav_bytes.len() {
        let chunk_id = &wav_bytes[offset..offset + 4];
        let chunk_size = u32::from_le_bytes([
            wav_bytes[offset + 4],
            wav_bytes[offset + 5],
            wav_bytes[offset + 6],
            wav_bytes[offset + 7],
        ]) as usize;
        let payload_start = offset + 8;
        let actual_size = chunk_size.min(wav_bytes.len().saturating_sub(payload_start));
        if chunk_id == b"data" {
            return Some((payload_start, actual_size));
        }
        let next = payload_start
            .saturating_add(chunk_size)
            .saturating_add(chunk_size & 1);
        if next <= offset || next > wav_bytes.len() {
            break;
        }
        offset = next;
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::audio::sound_cache::SourceSoundCacheCodec;
    use crate::audio::wav_vdat::WavCuePoint;
    use std::sync::atomic::{AtomicU64, Ordering};
    use std::time::{SystemTime, UNIX_EPOCH};

    static SEQ: AtomicU64 = AtomicU64::new(1);

    fn temp_dir(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos() as u64)
            .unwrap_or(0);
        let id = SEQ.fetch_add(1, Ordering::Relaxed);
        let dir = std::env::temp_dir()
            .join("manikin-custom-voice-tests")
            .join(format!("{tag}_{nanos:x}_{id}"));
        std::fs::create_dir_all(&dir).expect("mkdir temp");
        dir
    }

    fn build_pcm16_wav(
        sample_rate: u32,
        channels: u16,
        frames: usize,
        vdat: Option<&[u8]>,
        cue_sample: Option<u32>,
    ) -> Vec<u8> {
        let mut pcm = Vec::with_capacity(frames * channels as usize * 2);
        for i in 0..frames {
            let t = i as f32 / sample_rate as f32;
            let sample = (t * 440.0 * std::f32::consts::TAU).sin() * 0.5;
            let s16 = (sample * 32767.0).round() as i16;
            for _ in 0..channels {
                pcm.extend_from_slice(&s16.to_le_bytes());
            }
        }
        let mut chunks: Vec<(&[u8; 4], Vec<u8>)> = Vec::new();
        let mut fmt = Vec::with_capacity(16);
        fmt.extend_from_slice(&1u16.to_le_bytes());
        fmt.extend_from_slice(&channels.to_le_bytes());
        fmt.extend_from_slice(&sample_rate.to_le_bytes());
        let byte_rate = sample_rate * channels as u32 * 2;
        fmt.extend_from_slice(&byte_rate.to_le_bytes());
        fmt.extend_from_slice(&(channels * 2).to_le_bytes());
        fmt.extend_from_slice(&16u16.to_le_bytes());
        chunks.push((b"fmt ", fmt));
        chunks.push((b"data", pcm));

        if let Some(cue_pos) = cue_sample {
            let cue = WavCuePoint {
                id: 1,
                position: cue_pos,
                data_chunk_id: u32::from_le_bytes(*b"data"),
                chunk_start: 0,
                block_start: 0,
                sample_offset: cue_pos,
            };
            let mut cue_payload = Vec::with_capacity(28);
            cue_payload.extend_from_slice(&1u32.to_le_bytes());
            cue_payload.extend_from_slice(&cue.id.to_le_bytes());
            cue_payload.extend_from_slice(&cue.position.to_le_bytes());
            cue_payload.extend_from_slice(&cue.data_chunk_id.to_le_bytes());
            cue_payload.extend_from_slice(&cue.chunk_start.to_le_bytes());
            cue_payload.extend_from_slice(&cue.block_start.to_le_bytes());
            cue_payload.extend_from_slice(&cue.sample_offset.to_le_bytes());
            chunks.push((b"cue ", cue_payload));
        }

        if let Some(v) = vdat {
            chunks.push((b"VDAT", v.to_vec()));
        }

        let mut body = Vec::new();
        body.extend_from_slice(b"WAVE");
        for (id, data) in chunks {
            body.extend_from_slice(id);
            body.extend_from_slice(&(data.len() as u32).to_le_bytes());
            body.extend_from_slice(&data);
            if data.len() & 1 == 1 {
                body.push(0);
            }
        }
        let mut out = Vec::with_capacity(8 + body.len());
        out.extend_from_slice(b"RIFF");
        out.extend_from_slice(&(body.len() as u32).to_le_bytes());
        out.extend_from_slice(&body);
        out
    }

    #[test]
    fn scan_rules_priority_multi_survivor_filter_and_empty_error() {
        let dir = temp_dir("scan_rules");

        // Empty folder must fail pack build with NoSupportedAudioFiles.
        std::fs::write(dir.join("readme.txt"), b"hello").unwrap();
        let empty_scan = scan_custom_voice_folder(&dir, SurvivorId::Zoey).unwrap();
        assert!(empty_scan.entries.is_empty());
        assert_eq!(empty_scan.ignored_file_count, 1);
        assert!(matches!(
            build_custom_voice_pack_from_folder(
                &dir,
                SurvivorId::Zoey,
                &VoicePackBuildOptions::default()
            ),
            Err(CustomVoiceError::NoSupportedAudioFiles(_))
        ));

        // Populate standard target survivor path, other survivor path, and flat duplicate extensions.
        let teengirl_dir = dir.join("sound/player/survivor/voice/teengirl");
        let producer_dir = dir.join("sound/player/survivor/voice/producer");
        std::fs::create_dir_all(&teengirl_dir).unwrap();
        std::fs::create_dir_all(&producer_dir).unwrap();

        let wav = build_pcm16_wav(44_100, 1, 256, None, None);
        std::fs::write(teengirl_dir.join("Hurrah01.wav"), &wav).unwrap();
        std::fs::write(teengirl_dir.join("Hurrah01.mp3"), b"dummy").unwrap();
        std::fs::write(producer_dir.join("Taunt01.wav"), &wav).unwrap();
        std::fs::write(dir.join("HurtMinor01.ogg"), b"dummy").unwrap();
        std::fs::write(dir.join("HurtMinor01.flac"), b"dummy").unwrap();

        let scan = scan_custom_voice_folder(&dir, SurvivorId::Zoey).unwrap();
        assert_eq!(scan.voice_folder, "teengirl");
        // producer/Taunt01.wav is filtered out because teengirl/ exists!
        assert_eq!(scan.entries.len(), 2);
        assert_eq!(scan.wav_count, 1);
        assert_eq!(scan.flac_count, 1);
        assert_eq!(scan.ogg_count, 0);
        assert_eq!(scan.mp3_count, 0);
        assert_eq!(scan.duplicate_override_count, 2);

        let paths: Vec<&str> = scan
            .entries
            .iter()
            .map(|e| e.target_vpk_path.as_str())
            .collect();
        assert_eq!(
            paths,
            vec![
                "sound/player/survivor/voice/teengirl/hurrah01.wav",
                "sound/player/survivor/voice/teengirl/hurtminor01.wav",
            ]
        );
        assert_eq!(scan.format_breakdown(), "WAV 1 / FLAC 1");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn transcodes_48khz_stereo_wav_with_vdat_and_builds_sound_cache_v5() {
        let dir = temp_dir("transcode_pack");
        let vdat = b"PLAINTEXT\n{\nWORD hello 0.000 0.500\n}\n";
        let wav_48k_stereo = build_pcm16_wav(48_000, 2, 4800, Some(vdat), Some(2400));
        let wav_44k_mono = build_pcm16_wav(44_100, 1, 4410, None, None);

        std::fs::write(dir.join("Hurrah01.wav"), &wav_48k_stereo).unwrap();
        std::fs::create_dir_all(dir.join("dlc1")).unwrap();
        std::fs::write(dir.join("dlc1/WorldC1M1A01.wav"), &wav_44k_mono).unwrap();

        // Also verify symphonia decoder path directly on the 48kHz stereo WAV bytes.
        let symph = decode_with_symphonia(&wav_48k_stereo, "wav", Path::new("test.wav"))
            .expect("symphonia decodes 48kHz stereo wav");
        assert_eq!(symph.sample_rate, 48_000);
        assert_eq!(symph.channels, 2);
        assert_eq!(symph.frame_count(), 4800);

        let (scan, built) = build_custom_voice_pack_from_folder(
            &dir,
            SurvivorId::Rochelle,
            &VoicePackBuildOptions::default(),
        )
        .expect("build custom voice pack");

        assert_eq!(scan.entries.len(), 2);
        assert_eq!(built.manifest.target_survivor, SurvivorId::Rochelle);
        assert_eq!(built.manifest.voice_folder, "producer");
        assert_eq!(built.manifest.total_clip_count, 2);
        assert_eq!(built.vdat_preserved_clip_count, 1);

        // Verify sound/sound.cache v5 parses cleanly and every clip is 44100 Hz PCM16 Mono.
        let cache = SourceSoundCacheCodec::parse(&built.sound_cache_bytes)
            .expect("sound.cache v5 parses cleanly");
        assert_eq!(cache.len(), 2);
        for entry in &cache {
            assert_eq!(entry.sample_rate, 44_100);
            assert_eq!(entry.channels, 1);
            assert_eq!(entry.bits_per_sample, 16);
            assert!(entry
                .sound_relative_path
                .starts_with("player/survivor/voice/producer/"));
        }
        let hurrah = cache
            .iter()
            .find(|e| e.sound_relative_path.ends_with("hurrah01.wav"))
            .expect("hurrah01 in sound.cache");
        assert!(hurrah.vdat_payload.is_some());
        // Cue point scaled from 2400 @ 48kHz -> ~2205 @ 44.1kHz.
        assert!((hurrah.loop_start_sample - 2205).abs() <= 2);

        assert!(built
            .vpk_entries
            .iter()
            .any(|e| e.relative_path == "sound/sound.cache"));
        assert!(built
            .vpk_entries
            .iter()
            .any(|e| e.relative_path == "voice_manifest.json"));

        let _ = std::fs::remove_dir_all(&dir);
    }
}
