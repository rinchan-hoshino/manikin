//! End-to-end L4D2 survivor voice pack builder: unpacks cached GitHub voice pack `.zip`s
//! (or raw clip inputs), ensures L4D2 PCM16 Mono + Valve `VDAT` compliance, builds/merges
//! `sound/sound.cache` v5 and `voice_manifest.json`, and emits VPK entries ready for either
//! standalone voice VPKs or one-click merged character + voice VPKs.

use crate::audio::sound_cache::{SoundCacheEntry, SoundCacheError, SourceSoundCacheCodec};
use crate::audio::voice_catalog::{
    VoiceCatalogError, VoicePackClipEntry, VoicePackManifest, VoicePresetCatalog,
};
use crate::audio::wav_vdat::{
    VoiceDurationAlignMode, WavAudioFormat, WavConversionOptions, WavConversionResult, WavError,
    WavVdatCodec,
};
use crate::models::{SurvivorId, VoicePresetId};
use std::collections::HashSet;
use std::io::{Cursor, Read};
use thiserror::Error;
use zip::ZipArchive;

#[derive(Debug, Error)]
pub enum VoicePackError {
    #[error("No voice clips provided or found in voice pack archive")]
    EmptyPack,
    #[error("Voice preset cannot be None when building a voice pack")]
    PresetNone,
    #[error("WAV codec error: {0}")]
    Wav(#[from] WavError),
    #[error("sound.cache error: {0}")]
    SoundCache(#[from] SoundCacheError),
    #[error("Voice catalog error: {0}")]
    Catalog(#[from] VoiceCatalogError),
    #[error("ZIP archive error: {0}")]
    Zip(String),
    #[error("JSON serialization error: {0}")]
    Json(#[from] serde_json::Error),
}

/// Decoupled VPK file entry `(relative_path, data)` ready to hand to `VpkWriter`.
#[derive(Debug, Clone)]
pub struct VoiceVpkEntry {
    pub relative_path: String,
    pub data: Vec<u8>,
}

#[derive(Debug, Clone)]
pub struct VoiceClipInput {
    pub clip_name: String,
    pub replacement_wav_bytes: Vec<u8>,
    pub vanilla_reference_wav_bytes: Option<Vec<u8>>,
}

#[derive(Debug, Clone)]
pub struct VoicePackBuildOptions {
    pub fallback_sample_rate: u32,
    pub duration_align_mode: VoiceDurationAlignMode,
    pub normalize_peak: f32,
    pub pack_version: String,
    pub source_url: Option<String>,
    pub include_sound_cache: bool,
    pub include_manifest_json: bool,
    /// When true (default for pre-baked GitHub voice pack `.zip`s), WAVs that are already
    /// L4D2-compliant PCM16 Mono (11025/22050/44100 Hz) are kept bit-exact without re-encoding.
    pub passthrough_compliant_wavs: bool,
}

impl Default for VoicePackBuildOptions {
    fn default() -> Self {
        Self {
            fallback_sample_rate: 44100,
            duration_align_mode: VoiceDurationAlignMode::TimeScaleVdat,
            normalize_peak: 0.0,
            pack_version: "1.0.0".to_owned(),
            source_url: None,
            include_sound_cache: true,
            include_manifest_json: true,
            passthrough_compliant_wavs: true,
        }
    }
}

#[derive(Debug, Clone)]
pub struct VoicePackBuildResult {
    pub manifest: VoicePackManifest,
    pub vpk_entries: Vec<VoiceVpkEntry>,
    pub sound_cache_bytes: Vec<u8>,
    pub vdat_preserved_clip_count: usize,
}

pub struct SurvivorVoicePackBuilder;

impl SurvivorVoicePackBuilder {
    /// Converts a single replacement voice WAV using an optional vanilla reference WAV.
    pub fn process_voice_clip(
        replacement_wav_bytes: &[u8],
        vanilla_reference_wav_bytes: Option<&[u8]>,
        options: &VoicePackBuildOptions,
    ) -> Result<WavConversionResult, VoicePackError> {
        let replacement = WavVdatCodec::parse(replacement_wav_bytes)?;
        let vanilla = match vanilla_reference_wav_bytes.filter(|b| !b.is_empty()) {
            Some(bytes) => Some(WavVdatCodec::parse(bytes)?),
            None => None,
        };

        let target_rate = vanilla
            .as_ref()
            .map(|v| WavVdatCodec::snap_to_valid_l4d2_sample_rate(v.sample_rate))
            .unwrap_or_else(|| {
                WavVdatCodec::snap_to_valid_l4d2_sample_rate(options.fallback_sample_rate)
            });

        let conv_opts = WavConversionOptions {
            target_sample_rate: target_rate,
            duration_align_mode: options.duration_align_mode,
            reference_duration_seconds: vanilla.as_ref().map(|v| v.duration_seconds()),
            donor_vdat_chunk: vanilla
                .as_ref()
                .and_then(|v| v.vdat_chunk.clone())
                .or_else(|| replacement.vdat_chunk.clone()),
            donor_cue_points: vanilla
                .as_ref()
                .filter(|v| !v.cue_points.is_empty())
                .map(|v| v.cue_points.clone())
                .or_else(|| {
                    if replacement.cue_points.is_empty() {
                        None
                    } else {
                        Some(replacement.cue_points.clone())
                    }
                }),
            normalize_peak: options.normalize_peak,
        };

        Ok(WavVdatCodec::convert_for_l4d2(&replacement, &conv_opts))
    }

    /// Extracts all `.wav` voice clips from a cached GitHub voice pack `.zip` archive
    /// (e.g., `soft_loli__teenangst.zip`), validates their RIFF/PCM16/`VDAT` structure,
    /// generates `sound/sound.cache` v5, and emits VPK entries ready for merging or standalone export.
    pub fn build_from_cached_pack_zip(
        pack_zip_bytes: &[u8],
        survivor: SurvivorId,
        preset: VoicePresetId,
        options: &VoicePackBuildOptions,
    ) -> Result<VoicePackBuildResult, VoicePackError> {
        if preset == VoicePresetId::None {
            return Err(VoicePackError::PresetNone);
        }

        let cursor = Cursor::new(pack_zip_bytes);
        let mut archive =
            ZipArchive::new(cursor).map_err(|e| VoicePackError::Zip(e.to_string()))?;

        let mut clips: Vec<VoiceClipInput> = Vec::new();
        for i in 0..archive.len() {
            let mut entry = archive
                .by_index(i)
                .map_err(|e| VoicePackError::Zip(e.to_string()))?;
            if entry.is_dir() {
                continue;
            }
            let name = entry.name().replace('\\', "/");
            if !name.to_ascii_lowercase().ends_with(".wav") {
                continue;
            }
            let mut buf = Vec::with_capacity(entry.size() as usize);
            entry
                .read_to_end(&mut buf)
                .map_err(|e| VoicePackError::Zip(e.to_string()))?;
            clips.push(VoiceClipInput {
                clip_name: name,
                replacement_wav_bytes: buf,
                vanilla_reference_wav_bytes: None,
            });
        }

        clips.sort_by(|a, b| {
            a.clip_name
                .to_ascii_lowercase()
                .cmp(&b.clip_name.to_ascii_lowercase())
        });

        Self::build_voice_vpk_entries(survivor, preset, &clips, options)
    }

    /// Builds all VPK entries (`sound/player/survivor/voice/<voiceFolder>/*.wav`,
    /// `sound/sound.cache`, and `voice_manifest.json`) plus the [`VoicePackManifest`].
    pub fn build_voice_vpk_entries(
        survivor: SurvivorId,
        preset: VoicePresetId,
        clips: &[VoiceClipInput],
        options: &VoicePackBuildOptions,
    ) -> Result<VoicePackBuildResult, VoicePackError> {
        if preset == VoicePresetId::None {
            return Err(VoicePackError::PresetNone);
        }
        let voice_folder = VoicePresetCatalog::get_survivor_voice_folder(survivor);
        let preset_display_name = VoicePresetCatalog::embedded_catalog()
            .presets
            .iter()
            .find(|p| p.id.eq_ignore_ascii_case(preset.as_str()))
            .and_then(|p| p.display_names.get("en").cloned())
            .unwrap_or_else(|| preset.as_str().to_owned());
        let pack_id = format!("manikin_voice_{voice_folder}_{}", preset.as_str());

        Self::build_voice_vpk_entries_inner(
            survivor,
            preset,
            pack_id,
            preset_display_name,
            clips,
            options,
        )
    }

    /// Builds all VPK entries (`sound/player/survivor/voice/<voiceFolder>/*.wav`,
    /// `sound/sound.cache`, and `voice_manifest.json`) for a user-supplied custom voice folder,
    /// reusing the exact same VPK & `sound.cache` v5 pipeline as built-in presets.
    pub fn build_custom_voice_vpk_entries(
        survivor: SurvivorId,
        folder_label: &str,
        clips: &[VoiceClipInput],
        options: &VoicePackBuildOptions,
    ) -> Result<VoicePackBuildResult, VoicePackError> {
        let voice_folder = VoicePresetCatalog::get_survivor_voice_folder(survivor);
        let pack_id = format!("manikin_voice_{voice_folder}_custom");
        let display_name = format!("Custom Folder ({folder_label})");

        Self::build_voice_vpk_entries_inner(
            survivor,
            VoicePresetId::None,
            pack_id,
            display_name,
            clips,
            options,
        )
    }

    fn build_voice_vpk_entries_inner(
        survivor: SurvivorId,
        preset: VoicePresetId,
        pack_id: String,
        preset_display_name: String,
        clips: &[VoiceClipInput],
        options: &VoicePackBuildOptions,
    ) -> Result<VoicePackBuildResult, VoicePackError> {
        if clips.is_empty() {
            return Err(VoicePackError::EmptyPack);
        }

        let voice_folder = VoicePresetCatalog::get_survivor_voice_folder(survivor);

        let mut vpk_entries: Vec<VoiceVpkEntry> = Vec::with_capacity(clips.len() + 2);
        let mut cache_entries: Vec<SoundCacheEntry> = Vec::with_capacity(clips.len());
        let mut manifest_clips: Vec<VoicePackClipEntry> = Vec::with_capacity(clips.len());

        let mut total_bytes: u64 = 0;
        let mut vdat_count: usize = 0;
        let mut preview_rel_path: Option<String> = None;
        let mut preview_duration: f64 = 0.0;

        for clip in clips {
            let vpk_path = VoicePresetCatalog::map_clip_to_vpk_path(survivor, &clip.clip_name)?;

            let converted = if options.passthrough_compliant_wavs
                && clip.vanilla_reference_wav_bytes.is_none()
                && options.normalize_peak <= 0.0
            {
                try_passthrough_compliant_wav(&clip.replacement_wav_bytes)?
                    .unwrap_or(Self::process_voice_clip(
                        &clip.replacement_wav_bytes,
                        None,
                        options,
                    )?)
            } else {
                Self::process_voice_clip(
                    &clip.replacement_wav_bytes,
                    clip.vanilla_reference_wav_bytes.as_deref(),
                    options,
                )?
            };

            let sha = VoicePresetCatalog::compute_sha256_hex(&converted.wav_bytes);
            total_bytes += converted.wav_bytes.len() as u64;

            if converted.has_vdat() {
                vdat_count += 1;
            }
            if preview_rel_path.is_none() || vpk_path.ends_with("/hurrah01.wav") {
                preview_rel_path = Some(vpk_path.clone());
                preview_duration = converted.duration_seconds();
            }

            manifest_clips.push(VoicePackClipEntry {
                relative_path: vpk_path.clone(),
                sample_rate: converted.sample_rate,
                duration_seconds: (converted.duration_seconds() * 10_000.0).round() / 10_000.0,
                has_vdat: converted.has_vdat(),
                vdat_phoneme_count: converted.vdat_phoneme_count,
                sha256: sha,
            });

            cache_entries.push(SoundCacheEntry {
                sound_relative_path: SourceSoundCacheCodec::normalize_sound_cache_path(&vpk_path),
                file_timestamp: 0,
                format: WavAudioFormat::Pcm.as_u16() as u8,
                bits_per_sample: 16,
                channels: 1,
                sample_rate: converted.sample_rate as u16,
                data_size: converted.data_chunk_size as u32,
                sample_count: converted.sample_count as u32,
                loop_start_sample: converted.loop_start_sample,
                data_offset: converted.data_chunk_offset as u32,
                vdat_payload: converted.preserved_vdat_chunk,
            });

            vpk_entries.push(VoiceVpkEntry {
                relative_path: vpk_path,
                data: converted.wav_bytes,
            });
        }

        let sound_cache_bytes = SourceSoundCacheCodec::build(&cache_entries)?;
        if options.include_sound_cache {
            total_bytes += sound_cache_bytes.len() as u64;
            vpk_entries.push(VoiceVpkEntry {
                relative_path: "sound/sound.cache".to_owned(),
                data: sound_cache_bytes.clone(),
            });
        }

        let pack_sha256 = compute_pack_digest(survivor, preset, &manifest_clips);
        let manifest = VoicePackManifest {
            schema_version: VoicePackManifest::CURRENT_SCHEMA_VERSION,
            pack_id,
            preset_id: preset,
            preset_display_name,
            version: options.pack_version.clone(),
            target_survivor: survivor,
            voice_folder: voice_folder.to_owned(),
            total_clip_count: manifest_clips.len(),
            total_bytes,
            pack_sha256,
            preview_clip_relative_path: preview_rel_path,
            preview_duration_seconds: (preview_duration * 10_000.0).round() / 10_000.0,
            source_url: options.source_url.clone(),
            clips: manifest_clips,
        };

        if options.include_manifest_json {
            let manifest_bytes = serde_json::to_vec_pretty(&manifest)?;
            vpk_entries.push(VoiceVpkEntry {
                relative_path: "voice_manifest.json".to_owned(),
                data: manifest_bytes,
            });
        }

        Ok(VoicePackBuildResult {
            manifest,
            vpk_entries,
            sound_cache_bytes,
            vdat_preserved_clip_count: vdat_count,
        })
    }

    /// Merges voice pack entries into an existing list of character VPK entries.
    /// If the character entries already contain a `sound/sound.cache`, both v5 caches are merged!
    pub fn merge_into_character_vpk_entries(
        character_entries: &[VoiceVpkEntry],
        voice_pack: &VoicePackBuildResult,
    ) -> Result<Vec<VoiceVpkEntry>, VoicePackError> {
        let mut merged: Vec<VoiceVpkEntry> = Vec::with_capacity(
            character_entries.len() + voice_pack.vpk_entries.len(),
        );
        let mut seen: HashSet<String> = HashSet::new();
        let mut existing_sound_cache_idx: Option<usize> = None;

        for entry in character_entries {
            let norm = normalize_vpk_path(&entry.relative_path);
            if seen.insert(norm.clone()) {
                if norm == "sound/sound.cache" {
                    existing_sound_cache_idx = Some(merged.len());
                }
                merged.push(entry.clone());
            }
        }

        for entry in &voice_pack.vpk_entries {
            let norm = normalize_vpk_path(&entry.relative_path);
            if norm == "sound/sound.cache" {
                if let Some(idx) = existing_sound_cache_idx {
                    let combined = SourceSoundCacheCodec::merge_binaries(
                        &merged[idx].data,
                        &entry.data,
                    )?;
                    merged[idx].data = combined;
                    continue;
                }
            }
            if seen.insert(norm) {
                merged.push(entry.clone());
            }
        }

        Ok(merged)
    }

    /// Generates `addoninfo.txt` for a standalone L4D2 survivor voice VPK.
    pub fn build_voice_addon_info(
        title: &str,
        survivor: SurvivorId,
        preset_display_name_en: &str,
    ) -> String {
        let safe_title = title.replace('"', "'");
        format!(
            "\"AddonInfo\"\n{{\n    addonSteamAppID \"550\"\n    addontitle \"{safe_title}\"\n    addonversion \"1.0\"\n    addontagline \"Manikin {preset_display_name_en} Voice Pack for {survivor}\"\n    addonauthor \"Manikin\"\n    addonDescription \"L4D2 survivor voice pack with preserved Valve VDAT lip-sync choreography.\"\n    addonContent_Sound 1\n}}\n"
        )
    }
}

fn try_passthrough_compliant_wav(
    wav_bytes: &[u8],
) -> Result<Option<WavConversionResult>, VoicePackError> {
    let parsed = WavVdatCodec::parse(wav_bytes)?;
    let valid_rate = WavVdatCodec::SUPPORTED_L4D2_SAMPLE_RATES.contains(&parsed.sample_rate);
    if parsed.source_format != WavAudioFormat::Pcm
        || parsed.channels != 1
        || parsed.bits_per_sample != 16
        || !valid_rate
    {
        return Ok(None);
    }

    let Some((data_offset, data_size)) = find_data_chunk_bounds(wav_bytes) else {
        return Ok(None);
    };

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

    Ok(Some(WavConversionResult {
        wav_bytes: wav_bytes.to_vec(),
        sample_rate: parsed.sample_rate,
        channels: 1,
        bits_per_sample: 16,
        sample_count: parsed.frame_count(),
        data_chunk_offset: data_offset,
        data_chunk_size: data_size,
        preserved_vdat_chunk: parsed.vdat_chunk,
        vdat_phoneme_count: phoneme_count,
        loop_start_sample: loop_start,
    }))
}

fn find_data_chunk_bounds(wav_bytes: &[u8]) -> Option<(usize, usize)> {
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

fn compute_pack_digest(
    survivor: SurvivorId,
    preset: VoicePresetId,
    clips: &[VoicePackClipEntry],
) -> String {
    let mut sorted: Vec<&VoicePackClipEntry> = clips.iter().collect();
    sorted.sort_by(|a, b| {
        a.relative_path
            .to_ascii_lowercase()
            .cmp(&b.relative_path.to_ascii_lowercase())
    });
    let mut payload = format!("{}|{}\n", survivor.display_name(), preset.as_str());
    for c in sorted {
        payload.push_str(&c.relative_path);
        payload.push(':');
        payload.push_str(&c.sha256);
        payload.push('\n');
    }
    VoicePresetCatalog::compute_sha256_hex(payload.as_bytes())
}

fn normalize_vpk_path(path: &str) -> String {
    path.replace('\\', "/")
        .trim()
        .trim_start_matches('/')
        .to_ascii_lowercase()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    #[test]
    fn builds_real_soft_loli_teenangst_pack_with_vdat_and_sound_cache() {
        let Some(real_zip_path) = std::env::var_os("MANIKIN_TEST_VOICE_PACK_ZIP").map(PathBuf::from)
        else {
            // Skip gracefully when MANIKIN_TEST_VOICE_PACK_ZIP is not set
            return;
        };
        if !real_zip_path.exists() {
            return;
        }

        let zip_bytes = std::fs::read(real_zip_path).expect("read real voice pack zip");
        let cat = VoicePresetCatalog::embedded_catalog();
        let pack_meta =
            VoicePresetCatalog::find_pack(cat, VoicePresetId::SoftLoli, SurvivorId::Zoey)
                .expect("catalog has soft_loli__teenangst");

        // Verify SHA-256 & byte length match embedded catalog
        VoicePresetCatalog::verify_bytes(&zip_bytes, pack_meta.size_bytes, &pack_meta.sha256)
            .expect("real zip passes catalog SHA-256 verification");

        let opts = VoicePackBuildOptions::default();
        let result = SurvivorVoicePackBuilder::build_from_cached_pack_zip(
            &zip_bytes,
            SurvivorId::Zoey,
            VoicePresetId::SoftLoli,
            &opts,
        )
        .expect("build voice pack from real zip");

        assert_eq!(result.manifest.target_survivor, SurvivorId::Zoey);
        assert_eq!(result.manifest.voice_folder, "teengirl");
        assert_eq!(result.manifest.total_clip_count, pack_meta.clip_count);
        assert_eq!(result.vdat_preserved_clip_count, pack_meta.vdat_clip_count);
        assert!(result.vdat_preserved_clip_count >= 50);

        // Verify sound/sound.cache v5 parses cleanly with all 60 entries and VDAT payloads
        let parsed_cache = SourceSoundCacheCodec::parse(&result.sound_cache_bytes)
            .expect("sound.cache v5 parses");
        assert_eq!(parsed_cache.len(), pack_meta.clip_count);
        assert!(parsed_cache
            .iter()
            .all(|e| e.sound_relative_path.starts_with("player/survivor/voice/teengirl/")));
        assert!(parsed_cache.iter().any(|e| e.vdat_payload.is_some()));

        // Verify merging into character VPK entries preserves models and merges sound.cache
        let fake_char_entries = vec![
            VoiceVpkEntry {
                relative_path: "models/survivors/survivor_teenangst.mdl".into(),
                data: b"IDST".to_vec(),
            },
            VoiceVpkEntry {
                relative_path: "sound/sound.cache".into(),
                data: SourceSoundCacheCodec::build(&[SoundCacheEntry {
                    sound_relative_path: "player/survivor/voice/producer/hurrah01.wav".into(),
                    file_timestamp: 0,
                    format: 1,
                    bits_per_sample: 16,
                    channels: 1,
                    sample_rate: 44100,
                    data_size: 100,
                    sample_count: 50,
                    loop_start_sample: -1,
                    data_offset: 44,
                    vdat_payload: None,
                }])
                .unwrap(),
            },
        ];

        let merged =
            SurvivorVoicePackBuilder::merge_into_character_vpk_entries(&fake_char_entries, &result)
                .unwrap();
        let merged_cache_entry = merged
            .iter()
            .find(|e| e.relative_path == "sound/sound.cache")
            .unwrap();
        let merged_cache = SourceSoundCacheCodec::parse(&merged_cache_entry.data).unwrap();
        assert_eq!(merged_cache.len(), pack_meta.clip_count + 1);
    }
}
