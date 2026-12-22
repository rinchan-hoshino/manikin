//! Binary reader/writer and merger for Left 4 Dead 2 `sound/sound.cache` (v5) archive metadata.
//!
//! Stores exact sample rate, PCM data offset/length, loop point, and cached `VDAT` lip-sync
//! payload for every bundled survivor voice clip so L4D2 loads replacement audio cleanly.

use std::collections::BTreeMap;
use thiserror::Error;

#[derive(Debug, Error)]
pub enum SoundCacheError {
    #[error("Invalid sound.cache binary: {0}")]
    InvalidData(String),
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SoundCacheEntry {
    pub sound_relative_path: String,
    pub file_timestamp: u32,
    pub format: u8,
    pub bits_per_sample: u8,
    pub channels: u8,
    pub sample_rate: u16,
    pub data_size: u32,
    pub sample_count: u32,
    pub loop_start_sample: i32,
    pub data_offset: u32,
    pub vdat_payload: Option<Vec<u8>>,
}

pub struct SourceSoundCacheCodec;

impl SourceSoundCacheCodec {
    pub const L4D2_SOUND_CACHE_VERSION: i32 = 5;

    pub fn build(entries: &[SoundCacheEntry]) -> Result<Vec<u8>, SoundCacheError> {
        let mut sorted: Vec<&SoundCacheEntry> = entries.iter().collect();
        sorted.sort_by(|a, b| {
            Self::normalize_sound_cache_path(&a.sound_relative_path)
                .cmp(&Self::normalize_sound_cache_path(&b.sound_relative_path))
        });

        let mut out = Vec::with_capacity((entries.len() * 96).max(256));
        out.extend_from_slice(&Self::L4D2_SOUND_CACHE_VERSION.to_le_bytes());
        out.extend_from_slice(&(sorted.len() as i32).to_le_bytes());

        for e in sorted {
            let norm_path = Self::normalize_sound_cache_path(&e.sound_relative_path);
            let path_bytes = norm_path.as_bytes();
            if path_bytes.len() > u16::MAX as usize {
                return Err(SoundCacheError::InvalidData(format!(
                    "Sound path too long for sound.cache: {norm_path}"
                )));
            }

            out.extend_from_slice(&(path_bytes.len() as u16).to_le_bytes());
            out.extend_from_slice(path_bytes);
            out.extend_from_slice(&e.file_timestamp.to_le_bytes());
            out.push(e.format);
            out.push(e.bits_per_sample);
            out.push(e.channels);
            out.extend_from_slice(&e.sample_rate.to_le_bytes());
            out.extend_from_slice(&e.data_size.to_le_bytes());
            out.extend_from_slice(&e.sample_count.to_le_bytes());
            out.extend_from_slice(&e.loop_start_sample.to_le_bytes());
            out.extend_from_slice(&e.data_offset.to_le_bytes());

            let vdat = e.vdat_payload.as_deref().unwrap_or(&[]);
            let vdat_len = vdat.len().min(u16::MAX as usize);
            out.extend_from_slice(&(vdat_len as u16).to_le_bytes());
            if vdat_len > 0 {
                out.extend_from_slice(&vdat[..vdat_len]);
            }
        }

        Ok(out)
    }

    pub fn parse(cache_bytes: &[u8]) -> Result<Vec<SoundCacheEntry>, SoundCacheError> {
        if cache_bytes.len() < 8 {
            return Err(SoundCacheError::InvalidData(
                "sound.cache buffer is too short.".into(),
            ));
        }

        let version = i32::from_le_bytes([
            cache_bytes[0],
            cache_bytes[1],
            cache_bytes[2],
            cache_bytes[3],
        ]);
        if version != Self::L4D2_SOUND_CACHE_VERSION {
            return Err(SoundCacheError::InvalidData(format!(
                "Unsupported sound.cache version: {version} (expected {}).",
                Self::L4D2_SOUND_CACHE_VERSION
            )));
        }

        let count = i32::from_le_bytes([
            cache_bytes[4],
            cache_bytes[5],
            cache_bytes[6],
            cache_bytes[7],
        ]);
        if count < 0 {
            return Err(SoundCacheError::InvalidData(format!(
                "Invalid sound.cache entry count: {count}."
            )));
        }

        let mut entries = Vec::with_capacity(count as usize);
        let mut offset = 8usize;
        for i in 0..count as usize {
            if offset + 2 > cache_bytes.len() {
                return Err(SoundCacheError::InvalidData(format!(
                    "Truncated sound.cache entry {i}."
                )));
            }
            let name_len =
                u16::from_le_bytes([cache_bytes[offset], cache_bytes[offset + 1]]) as usize;
            offset += 2;
            if offset + name_len + 27 > cache_bytes.len() {
                return Err(SoundCacheError::InvalidData(format!(
                    "Truncated sound.cache entry payload at index {i}."
                )));
            }

            let path = String::from_utf8_lossy(&cache_bytes[offset..offset + name_len]).into_owned();
            offset += name_len;

            let file_timestamp = u32::from_le_bytes([
                cache_bytes[offset],
                cache_bytes[offset + 1],
                cache_bytes[offset + 2],
                cache_bytes[offset + 3],
            ]);
            offset += 4;

            let format = cache_bytes[offset];
            let bits_per_sample = cache_bytes[offset + 1];
            let channels = cache_bytes[offset + 2];
            offset += 3;

            let sample_rate =
                u16::from_le_bytes([cache_bytes[offset], cache_bytes[offset + 1]]);
            offset += 2;

            let data_size = u32::from_le_bytes([
                cache_bytes[offset],
                cache_bytes[offset + 1],
                cache_bytes[offset + 2],
                cache_bytes[offset + 3],
            ]);
            offset += 4;

            let sample_count = u32::from_le_bytes([
                cache_bytes[offset],
                cache_bytes[offset + 1],
                cache_bytes[offset + 2],
                cache_bytes[offset + 3],
            ]);
            offset += 4;

            let loop_start_sample = i32::from_le_bytes([
                cache_bytes[offset],
                cache_bytes[offset + 1],
                cache_bytes[offset + 2],
                cache_bytes[offset + 3],
            ]);
            offset += 4;

            let data_offset = u32::from_le_bytes([
                cache_bytes[offset],
                cache_bytes[offset + 1],
                cache_bytes[offset + 2],
                cache_bytes[offset + 3],
            ]);
            offset += 4;

            let vdat_len =
                u16::from_le_bytes([cache_bytes[offset], cache_bytes[offset + 1]]) as usize;
            offset += 2;

            if offset + vdat_len > cache_bytes.len() {
                return Err(SoundCacheError::InvalidData(format!(
                    "Truncated sound.cache VDAT payload at index {i}."
                )));
            }

            let vdat_payload = if vdat_len > 0 {
                Some(cache_bytes[offset..offset + vdat_len].to_vec())
            } else {
                None
            };
            offset += vdat_len;

            entries.push(SoundCacheEntry {
                sound_relative_path: path,
                file_timestamp,
                format,
                bits_per_sample,
                channels,
                sample_rate,
                data_size,
                sample_count,
                loop_start_sample,
                data_offset,
                vdat_payload,
            });
        }

        Ok(entries)
    }

    /// Merges `overlay` entries onto `base` entries (overlay wins on identical normalized paths)
    /// and returns a deterministic sorted list.
    pub fn merge_entries(
        base: &[SoundCacheEntry],
        overlay: &[SoundCacheEntry],
    ) -> Vec<SoundCacheEntry> {
        let mut map: BTreeMap<String, SoundCacheEntry> = BTreeMap::new();
        for e in base.iter().chain(overlay.iter()) {
            let key = Self::normalize_sound_cache_path(&e.sound_relative_path);
            let mut normalized = e.clone();
            normalized.sound_relative_path = key.clone();
            map.insert(key, normalized);
        }
        map.into_values().collect()
    }

    /// Parses two binary `sound.cache` buffers, merges them (`overlay` overrides `base`),
    /// and encodes the merged v5 `sound.cache` binary.
    pub fn merge_binaries(
        base_bytes: &[u8],
        overlay_bytes: &[u8],
    ) -> Result<Vec<u8>, SoundCacheError> {
        let base = Self::parse(base_bytes)?;
        let overlay = Self::parse(overlay_bytes)?;
        let merged = Self::merge_entries(&base, &overlay);
        Self::build(&merged)
    }

    pub fn normalize_sound_cache_path(path: &str) -> String {
        let norm = path
            .replace('\\', "/")
            .trim()
            .trim_start_matches('/')
            .to_ascii_lowercase();
        norm.strip_prefix("sound/").unwrap_or(&norm).to_owned()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn roundtrips_and_merges_v5_sound_cache() {
        let e1 = SoundCacheEntry {
            sound_relative_path: "sound/player/survivor/voice/teengirl/hurrah01.wav".into(),
            file_timestamp: 0,
            format: 1,
            bits_per_sample: 16,
            channels: 1,
            sample_rate: 44100,
            data_size: 88200,
            sample_count: 44100,
            loop_start_sample: -1,
            data_offset: 44,
            vdat_payload: Some(b"VERSION 1.0\n".to_vec()),
        };
        let e2 = SoundCacheEntry {
            sound_relative_path: "player/survivor/voice/producer/hurrah01.wav".into(),
            file_timestamp: 0,
            format: 1,
            bits_per_sample: 16,
            channels: 1,
            sample_rate: 22050,
            data_size: 44100,
            sample_count: 22050,
            loop_start_sample: 100,
            data_offset: 44,
            vdat_payload: None,
        };

        let b1 = SourceSoundCacheCodec::build(std::slice::from_ref(&e1)).unwrap();
        let b2 = SourceSoundCacheCodec::build(std::slice::from_ref(&e2)).unwrap();
        let merged = SourceSoundCacheCodec::merge_binaries(&b1, &b2).unwrap();
        let parsed = SourceSoundCacheCodec::parse(&merged).unwrap();

        assert_eq!(parsed.len(), 2);
        assert_eq!(
            parsed[0].sound_relative_path,
            "player/survivor/voice/producer/hurrah01.wav"
        );
        assert_eq!(
            parsed[1].sound_relative_path,
            "player/survivor/voice/teengirl/hurrah01.wav"
        );
        assert_eq!(
            parsed[1].vdat_payload.as_deref(),
            Some(&b"VERSION 1.0\n"[..])
        );
    }
}
