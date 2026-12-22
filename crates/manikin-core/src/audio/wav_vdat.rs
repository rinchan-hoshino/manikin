//! Pure Rust RIFF/WAVE + Valve `VDAT` lip-sync chunk codec and Lanczos-3 resampler for
//! Left 4 Dead 2 survivor voice packs.
//!
//! Supports PCM8/PCM16/PCM24/PCM32/IEEE-Float32/Float64 and `WAVE_FORMAT_EXTENSIBLE` inputs,
//! downmixes to mono, resamples cleanly to L4D2-compliant 16-bit PCM (44100/22050/11025 Hz),
//! scales `cue ` loop markers, and preserves or time-scales Valve `VDAT` phoneme choreography.

use once_cell::sync::Lazy;
use regex::Regex;
use thiserror::Error;

#[derive(Debug, Error)]
pub enum WavError {
    #[error("Invalid WAV data: {0}")]
    InvalidData(String),
    #[error("Unsupported WAV format: {0}")]
    UnsupportedFormat(String),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u16)]
pub enum WavAudioFormat {
    Pcm = 1,
    IeeeFloat = 3,
    Extensible = 0xFFFE,
    Unknown(u16),
}

impl WavAudioFormat {
    pub const fn from_u16(tag: u16) -> Self {
        match tag {
            1 => Self::Pcm,
            3 => Self::IeeeFloat,
            0xFFFE => Self::Extensible,
            other => Self::Unknown(other),
        }
    }

    pub const fn as_u16(self) -> u16 {
        match self {
            Self::Pcm => 1,
            Self::IeeeFloat => 3,
            Self::Extensible => 0xFFFE,
            Self::Unknown(v) => v,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum VoiceDurationAlignMode {
    /// Keep the replacement audio's natural duration and preserve VDAT verbatim.
    PreserveExact,
    /// Keep the replacement audio's natural duration and proportionally scale VDAT timestamps.
    #[default]
    TimeScaleVdat,
    /// Pad with silence or fade-out/trim to match the vanilla reference duration.
    PadOrTrimToReference,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct WavCuePoint {
    pub id: u32,
    pub position: u32,
    pub data_chunk_id: u32,
    pub chunk_start: u32,
    pub block_start: u32,
    pub sample_offset: u32,
}

#[derive(Debug, Clone)]
pub struct WavFileData {
    pub sample_rate: u32,
    pub channels: u16,
    pub bits_per_sample: u16,
    pub source_format: WavAudioFormat,
    /// Normalized `[-1, 1]` interleaved floating-point samples (`frame_count * channels`).
    pub interleaved_samples: Vec<f32>,
    /// Raw Valve `VDAT` lip-sync chunk bytes (if present in the RIFF container).
    pub vdat_chunk: Option<Vec<u8>>,
    /// Optional RIFF `cue ` points (loop/sync markers).
    pub cue_points: Vec<WavCuePoint>,
}

impl WavFileData {
    #[inline]
    pub fn frame_count(&self) -> usize {
        if self.channels > 0 {
            self.interleaved_samples.len() / self.channels as usize
        } else {
            0
        }
    }

    #[inline]
    pub fn duration_seconds(&self) -> f64 {
        if self.sample_rate > 0 {
            self.frame_count() as f64 / self.sample_rate as f64
        } else {
            0.0
        }
    }

    #[inline]
    pub fn has_vdat(&self) -> bool {
        self.vdat_chunk.as_ref().is_some_and(|v| !v.is_empty())
    }
}

#[derive(Debug, Clone)]
pub struct WavConversionOptions {
    pub target_sample_rate: u32,
    pub duration_align_mode: VoiceDurationAlignMode,
    pub reference_duration_seconds: Option<f64>,
    pub donor_vdat_chunk: Option<Vec<u8>>,
    pub donor_cue_points: Option<Vec<WavCuePoint>>,
    pub normalize_peak: f32,
}

impl Default for WavConversionOptions {
    fn default() -> Self {
        Self {
            target_sample_rate: 44100,
            duration_align_mode: VoiceDurationAlignMode::TimeScaleVdat,
            reference_duration_seconds: None,
            donor_vdat_chunk: None,
            donor_cue_points: None,
            normalize_peak: 0.0,
        }
    }
}

#[derive(Debug, Clone)]
pub struct WavConversionResult {
    pub wav_bytes: Vec<u8>,
    pub sample_rate: u32,
    pub channels: u16,
    pub bits_per_sample: u16,
    pub sample_count: usize,
    pub data_chunk_offset: usize,
    pub data_chunk_size: usize,
    pub preserved_vdat_chunk: Option<Vec<u8>>,
    pub vdat_phoneme_count: usize,
    pub loop_start_sample: i32,
}

impl WavConversionResult {
    #[inline]
    pub fn duration_seconds(&self) -> f64 {
        if self.sample_rate > 0 {
            self.sample_count as f64 / self.sample_rate as f64
        } else {
            0.0
        }
    }

    #[inline]
    pub fn has_vdat(&self) -> bool {
        self.preserved_vdat_chunk
            .as_ref()
            .is_some_and(|v| !v.is_empty())
    }
}

static VDAT_WORD_REGEX: Lazy<Regex> = Lazy::new(|| {
    Regex::new(r"^(\s*WORD\s+\S+\s+)([+-]?\d+(?:\.\d+)?)(\s+)([+-]?\d+(?:\.\d+)?)(\s*)$")
        .expect("valid vdat word regex")
});

static VDAT_PHONEME_REGEX: Lazy<Regex> = Lazy::new(|| {
    Regex::new(
        r"^(\s*\d+\s+\S+\s+)([+-]?\d+(?:\.\d+)?)(\s+)([+-]?\d+(?:\.\d+)?)(\s+[+-]?\d+(?:\.\d+)?)(\s*)$",
    )
    .expect("valid vdat phoneme regex")
});

static VDAT_EMPHASIS_REGEX: Lazy<Regex> = Lazy::new(|| {
    Regex::new(r"^(\s*)([+-]?\d+(?:\.\d+)?)(\s+[+-]?\d+(?:\.\d+)?)(\s*)$")
        .expect("valid vdat emphasis regex")
});

pub struct WavVdatCodec;

impl WavVdatCodec {
    pub const SUPPORTED_L4D2_SAMPLE_RATES: [u32; 3] = [11025, 22050, 44100];

    /// Parses a RIFF/WAVE buffer including its audio samples, optional `cue ` markers,
    /// and optional Valve `VDAT` lip-sync chunk.
    pub fn parse(wav_bytes: &[u8]) -> Result<WavFileData, WavError> {
        if wav_bytes.len() < 12 {
            return Err(WavError::InvalidData(
                "WAV buffer is too short to contain a RIFF header.".into(),
            ));
        }
        if &wav_bytes[0..4] != b"RIFF" || &wav_bytes[8..12] != b"WAVE" {
            return Err(WavError::InvalidData(
                "Invalid RIFF/WAVE header signature.".into(),
            ));
        }

        let mut found_fmt = false;
        let mut found_data = false;
        let mut audio_format = WavAudioFormat::Pcm;
        let mut channels: u16 = 0;
        let mut sample_rate: u32 = 0;
        let mut bits_per_sample: u16 = 0;
        let mut raw_audio: &[u8] = &[];
        let mut vdat_chunk: Option<Vec<u8>> = None;
        let mut cue_points: Vec<WavCuePoint> = Vec::new();

        let mut offset = 12usize;
        while offset + 8 <= wav_bytes.len() {
            let chunk_id = &wav_bytes[offset..offset + 4];
            let chunk_size = read_u32_le(&wav_bytes[offset + 4..offset + 8]) as usize;
            let payload_start = offset + 8;
            let available = wav_bytes.len().saturating_sub(payload_start);
            let actual_size = chunk_size.min(available);
            let payload = &wav_bytes[payload_start..payload_start + actual_size];

            if chunk_id == b"fmt " {
                if payload.len() < 16 {
                    return Err(WavError::InvalidData("WAV fmt chunk is truncated.".into()));
                }
                let fmt_tag = read_u16_le(&payload[0..2]);
                channels = read_u16_le(&payload[2..4]);
                sample_rate = read_u32_le(&payload[4..8]);
                bits_per_sample = read_u16_le(&payload[14..16]);

                if fmt_tag == WavAudioFormat::Extensible.as_u16() && payload.len() >= 40 {
                    let sub_tag = read_u16_le(&payload[24..26]);
                    audio_format = WavAudioFormat::from_u16(sub_tag);
                } else {
                    audio_format = WavAudioFormat::from_u16(fmt_tag);
                }

                if channels == 0 || sample_rate == 0 || bits_per_sample == 0 {
                    return Err(WavError::InvalidData(format!(
                        "Invalid WAV fmt parameters: {channels}ch, {sample_rate}Hz, {bits_per_sample}-bit."
                    )));
                }
                found_fmt = true;
            } else if chunk_id == b"data" {
                raw_audio = payload;
                found_data = true;
            } else if chunk_id == b"VDAT" {
                vdat_chunk = Some(payload.to_vec());
            } else if chunk_id == b"cue " && payload.len() >= 4 {
                let count = read_u32_le(&payload[0..4]) as usize;
                let mut cue_off = 4usize;
                for _ in 0..count {
                    if cue_off + 24 > payload.len() {
                        break;
                    }
                    cue_points.push(WavCuePoint {
                        id: read_u32_le(&payload[cue_off..cue_off + 4]),
                        position: read_u32_le(&payload[cue_off + 4..cue_off + 8]),
                        data_chunk_id: read_u32_le(&payload[cue_off + 8..cue_off + 12]),
                        chunk_start: read_u32_le(&payload[cue_off + 12..cue_off + 16]),
                        block_start: read_u32_le(&payload[cue_off + 16..cue_off + 20]),
                        sample_offset: read_u32_le(&payload[cue_off + 20..cue_off + 24]),
                    });
                    cue_off += 24;
                }
            }

            // RIFF chunks are word-aligned (padded to even byte boundary)
            let next = payload_start
                .saturating_add(chunk_size)
                .saturating_add(chunk_size & 1);
            if next <= offset || next > wav_bytes.len() {
                break;
            }
            offset = next;
        }

        if !found_fmt {
            return Err(WavError::InvalidData(
                "WAV file is missing required 'fmt ' chunk.".into(),
            ));
        }
        if !found_data {
            return Err(WavError::InvalidData(
                "WAV file is missing required 'data' chunk.".into(),
            ));
        }

        let interleaved_samples =
            decode_samples_to_float(raw_audio, audio_format, bits_per_sample, channels)?;

        Ok(WavFileData {
            sample_rate,
            channels,
            bits_per_sample,
            source_format: audio_format,
            interleaved_samples,
            vdat_chunk,
            cue_points,
        })
    }

    /// Converts any parsed WAV into an L4D2-compliant 16-bit PCM Mono WAV at the requested sample
    /// rate, preserving or time-scaling Valve `VDAT` lip-sync metadata and `cue ` markers.
    pub fn convert_for_l4d2(
        source: &WavFileData,
        options: &WavConversionOptions,
    ) -> WavConversionResult {
        let target_rate = Self::snap_to_valid_l4d2_sample_rate(options.target_sample_rate);

        // 1. Downmix to mono
        let mono = downmix_to_mono(&source.interleaved_samples, source.channels);

        // 2. Resample to target L4D2 sample rate (44100 / 22050 / 11025 Hz)
        let mut resampled = if source.sample_rate == target_rate {
            mono
        } else {
            resample_lanczos3(&mono, source.sample_rate, target_rate)
        };

        // 3. Optional peak normalization
        if options.normalize_peak > 0.0 && options.normalize_peak <= 1.0 && !resampled.is_empty() {
            let max_abs = resampled
                .iter()
                .fold(0.0f32, |acc, &v| acc.max(v.abs()));
            if max_abs > 1e-5 {
                let gain = options.normalize_peak / max_abs;
                for s in &mut resampled {
                    *s *= gain;
                }
            }
        }

        // 4. Optional duration alignment to vanilla reference
        let natural_duration = if target_rate > 0 {
            resampled.len() as f64 / target_rate as f64
        } else {
            0.0
        };
        if options.duration_align_mode == VoiceDurationAlignMode::PadOrTrimToReference {
            if let Some(ref_dur) = options.reference_duration_seconds.filter(|&d| d > 0.0) {
                let target_samples = ((ref_dur * target_rate as f64).round() as usize).max(1);
                resampled = pad_or_trim_samples(&resampled, target_samples, target_rate);
            }
        }

        let final_duration = if target_rate > 0 {
            resampled.len() as f64 / target_rate as f64
        } else {
            0.0
        };

        // 5. Preserve or time-scale Valve VDAT lip-sync chunk
        let raw_vdat: Option<&[u8]> = options
            .donor_vdat_chunk
            .as_deref()
            .filter(|v| !v.is_empty())
            .or_else(|| source.vdat_chunk.as_deref().filter(|v| !v.is_empty()));

        let final_vdat: Option<Vec<u8>> = raw_vdat.map(|raw| {
            if options.duration_align_mode == VoiceDurationAlignMode::TimeScaleVdat {
                let ref_dur = options
                    .reference_duration_seconds
                    .filter(|&d| d > 0.0)
                    .unwrap_or_else(|| {
                        let sd = source.duration_seconds();
                        if sd > 0.0 {
                            sd
                        } else {
                            natural_duration
                        }
                    });
                if ref_dur > 1e-5
                    && final_duration > 1e-5
                    && (final_duration - ref_dur).abs() > 1e-4
                {
                    return Self::scale_plaintext_vdat_timestamps(raw, ref_dur, final_duration);
                }
            }
            raw.to_vec()
        });

        let phoneme_count = final_vdat
            .as_deref()
            .map(Self::count_vdat_phonemes)
            .unwrap_or(0);

        // 6. Scale cue points to target sample rate
        let source_cues: &[WavCuePoint] = options
            .donor_cue_points
            .as_deref()
            .unwrap_or(&source.cue_points);
        let mut scaled_cues: Vec<WavCuePoint> = Vec::new();
        let mut loop_start_sample: i32 = -1;
        if !source_cues.is_empty() && source.sample_rate > 0 {
            let rate_ratio = target_rate as f64 / source.sample_rate as f64;
            let max_idx = resampled.len().saturating_sub(1) as f64;
            scaled_cues.reserve(source_cues.len());
            for c in source_cues {
                let scaled_offset =
                    ((c.sample_offset as f64 * rate_ratio).round()).clamp(0.0, max_idx) as u32;
                let scaled_pos =
                    ((c.position as f64 * rate_ratio).round()).clamp(0.0, max_idx) as u32;
                scaled_cues.push(WavCuePoint {
                    position: scaled_pos,
                    sample_offset: scaled_offset,
                    ..*c
                });
                if loop_start_sample < 0 {
                    loop_start_sample = scaled_offset as i32;
                }
            }
        }

        // 7. Encode PCM16 Mono RIFF/WAVE + optional cue + trailing VDAT
        let (encoded, data_offset, data_size) = Self::encode_pcm16_mono_wav(
            &resampled,
            target_rate,
            final_vdat.as_deref(),
            if scaled_cues.is_empty() {
                None
            } else {
                Some(&scaled_cues)
            },
        );

        WavConversionResult {
            wav_bytes: encoded,
            sample_rate: target_rate,
            channels: 1,
            bits_per_sample: 16,
            sample_count: resampled.len(),
            data_chunk_offset: data_offset,
            data_chunk_size: data_size,
            preserved_vdat_chunk: final_vdat,
            vdat_phoneme_count: phoneme_count,
            loop_start_sample,
        }
    }

    /// Encodes mono floating-point samples into a valid RIFF/WAVE 16-bit PCM Mono file,
    /// optionally embedding `cue ` and Valve `VDAT` chunks.
    /// Returns `(wav_bytes, data_payload_offset, data_payload_size)`.
    pub fn encode_pcm16_mono_wav(
        mono_samples: &[f32],
        sample_rate: u32,
        vdat_chunk: Option<&[u8]>,
        cue_points: Option<&[WavCuePoint]>,
    ) -> (Vec<u8>, usize, usize) {
        let sample_count = mono_samples.len();
        let data_payload_size = sample_count * 2;
        let data_pad = data_payload_size & 1;

        let cues = cue_points.filter(|c| !c.is_empty());
        let cue_payload_size = cues.map_or(0, |c| 4 + c.len() * 24);
        let cue_total_size = if cue_payload_size > 0 {
            8 + cue_payload_size
        } else {
            0
        };

        let vdat = vdat_chunk.filter(|v| !v.is_empty());
        let vdat_payload_size = vdat.map_or(0, |v| v.len());
        let vdat_pad = vdat_payload_size & 1;
        let vdat_total_size = if vdat_payload_size > 0 {
            8 + vdat_payload_size + vdat_pad
        } else {
            0
        };

        let total_size =
            12 + 24 + 8 + data_payload_size + data_pad + cue_total_size + vdat_total_size;
        let mut out = Vec::with_capacity(total_size);

        // RIFF header
        out.extend_from_slice(b"RIFF");
        out.extend_from_slice(&((total_size - 8) as u32).to_le_bytes());
        out.extend_from_slice(b"WAVE");

        // fmt chunk (16 bytes, PCM16 Mono)
        out.extend_from_slice(b"fmt ");
        out.extend_from_slice(&16u32.to_le_bytes());
        out.extend_from_slice(&WavAudioFormat::Pcm.as_u16().to_le_bytes());
        out.extend_from_slice(&1u16.to_le_bytes()); // Mono
        out.extend_from_slice(&sample_rate.to_le_bytes());
        out.extend_from_slice(&(sample_rate * 2).to_le_bytes()); // ByteRate
        out.extend_from_slice(&2u16.to_le_bytes()); // BlockAlign
        out.extend_from_slice(&16u16.to_le_bytes()); // BitsPerSample

        // data chunk
        out.extend_from_slice(b"data");
        out.extend_from_slice(&(data_payload_size as u32).to_le_bytes());
        let data_payload_offset = out.len(); // 44

        for &s in mono_samples {
            let clamped = s.clamp(-1.0, 1.0);
            let pcm: i16 = if clamped >= 1.0 {
                i16::MAX
            } else {
                (clamped * 32767.0).round() as i16
            };
            out.extend_from_slice(&pcm.to_le_bytes());
        }
        if data_pad != 0 {
            out.push(0);
        }

        // Optional cue chunk
        if let Some(cues) = cues {
            out.extend_from_slice(b"cue ");
            out.extend_from_slice(&(cue_payload_size as u32).to_le_bytes());
            out.extend_from_slice(&(cues.len() as u32).to_le_bytes());
            for c in cues {
                out.extend_from_slice(&c.id.to_le_bytes());
                out.extend_from_slice(&c.position.to_le_bytes());
                out.extend_from_slice(&c.data_chunk_id.to_le_bytes());
                out.extend_from_slice(&c.chunk_start.to_le_bytes());
                out.extend_from_slice(&c.block_start.to_le_bytes());
                out.extend_from_slice(&c.sample_offset.to_le_bytes());
            }
        }

        // Optional Valve VDAT lip-sync chunk
        if let Some(vdat) = vdat {
            out.extend_from_slice(b"VDAT");
            out.extend_from_slice(&(vdat.len() as u32).to_le_bytes());
            out.extend_from_slice(vdat);
            if vdat_pad != 0 {
                out.push(0);
            }
        }

        (out, data_payload_offset, data_payload_size)
    }

    /// Scales all `WORD`, phoneme, and `EMPHASIS` timestamps inside a plaintext Valve `VDAT`
    /// chunk from `old_duration_seconds` to `new_duration_seconds`.
    pub fn scale_plaintext_vdat_timestamps(
        vdat_bytes: &[u8],
        old_duration_seconds: f64,
        new_duration_seconds: f64,
    ) -> Vec<u8> {
        if vdat_bytes.is_empty() || old_duration_seconds <= 1e-6 || new_duration_seconds <= 1e-6 {
            return vdat_bytes.to_vec();
        }
        if !Self::is_plaintext_vdat(vdat_bytes) {
            return vdat_bytes.to_vec();
        }

        let scale = new_duration_seconds / old_duration_seconds;
        let had_null = *vdat_bytes.last().unwrap_or(&1) == 0;
        let slice = if had_null {
            &vdat_bytes[..vdat_bytes.len() - 1]
        } else {
            vdat_bytes
        };
        let text = String::from_utf8_lossy(slice);
        let line_ending = if text.contains("\r\n") { "\r\n" } else { "\n" };
        let normalized = text.replace("\r\n", "\n");

        let mut out = String::with_capacity(text.len() + 64);
        let mut in_emphasis = false;
        let mut emphasis_depth = 0i32;

        for (i, line) in normalized.split('\n').enumerate() {
            let trimmed = line.trim();
            if trimmed.eq_ignore_ascii_case("EMPHASIS") {
                in_emphasis = true;
                emphasis_depth = 0;
            } else if in_emphasis {
                if trimmed == "{" {
                    emphasis_depth += 1;
                } else if trimmed == "}" {
                    emphasis_depth -= 1;
                    if emphasis_depth <= 0 {
                        in_emphasis = false;
                    }
                }
            }

            let rewritten = if let Some(caps) = VDAT_WORD_REGEX.captures(line) {
                let t0: f64 = caps[2].parse().unwrap_or(0.0);
                let t1: f64 = caps[4].parse().unwrap_or(0.0);
                let s0 = (t0 * scale).clamp(0.0, new_duration_seconds);
                let s1 = (t1 * scale).clamp(s0, new_duration_seconds);
                format!("{}{s0:.3}{}{s1:.3}{}", &caps[1], &caps[3], &caps[5])
            } else if let Some(caps) = VDAT_PHONEME_REGEX.captures(line) {
                let t0: f64 = caps[2].parse().unwrap_or(0.0);
                let t1: f64 = caps[4].parse().unwrap_or(0.0);
                let s0 = (t0 * scale).clamp(0.0, new_duration_seconds);
                let s1 = (t1 * scale).clamp(s0, new_duration_seconds);
                format!(
                    "{}{s0:.3}{}{s1:.3}{}{}",
                    &caps[1], &caps[3], &caps[5], &caps[6]
                )
            } else if in_emphasis && emphasis_depth > 0 {
                if let Some(caps) = VDAT_EMPHASIS_REGEX.captures(line) {
                    let t: f64 = caps[2].parse().unwrap_or(0.0);
                    let st = (t * scale).clamp(0.0, new_duration_seconds);
                    format!("{}{st:.3}{}{}", &caps[1], &caps[3], &caps[4])
                } else {
                    line.to_owned()
                }
            } else {
                line.to_owned()
            };

            if i > 0 {
                out.push_str(line_ending);
            }
            out.push_str(&rewritten);
        }

        let mut encoded = out.into_bytes();
        if had_null {
            encoded.push(0);
        }
        encoded
    }

    pub fn is_plaintext_vdat(vdat_bytes: &[u8]) -> bool {
        if vdat_bytes.len() < 8 {
            return false;
        }
        let len = vdat_bytes.len().min(128);
        let head = String::from_utf8_lossy(&vdat_bytes[..len]).to_ascii_uppercase();
        head.contains("VERSION") || head.contains("WORDS") || head.contains("PLAINTEXT")
    }

    pub fn count_vdat_phonemes(vdat_bytes: &[u8]) -> usize {
        if !Self::is_plaintext_vdat(vdat_bytes) {
            return 0;
        }
        let text = String::from_utf8_lossy(vdat_bytes);
        text.lines()
            .filter(|line| VDAT_PHONEME_REGEX.is_match(line.trim_end_matches('\r')))
            .count()
    }

    pub const fn snap_to_valid_l4d2_sample_rate(requested_hz: u32) -> u32 {
        if requested_hz <= 16537 {
            11025
        } else if requested_hz <= 33075 {
            22050
        } else {
            44100
        }
    }
}

fn read_u16_le(b: &[u8]) -> u16 {
    u16::from_le_bytes([b[0], b[1]])
}

fn read_u32_le(b: &[u8]) -> u32 {
    u32::from_le_bytes([b[0], b[1], b[2], b[3]])
}

fn decode_samples_to_float(
    raw: &[u8],
    format: WavAudioFormat,
    bits_per_sample: u16,
    channels: u16,
) -> Result<Vec<f32>, WavError> {
    let bytes_per_sample = (bits_per_sample / 8) as usize;
    if bytes_per_sample == 0 || channels == 0 {
        return Err(WavError::InvalidData(format!(
            "Unsupported WAV sample width: {bits_per_sample}-bit."
        )));
    }

    let total_samples = raw.len() / bytes_per_sample;
    let frame_count = total_samples / channels as usize;
    let aligned_samples = frame_count * channels as usize;
    let mut output = vec![0.0f32; aligned_samples];

    match (format, bits_per_sample) {
        (WavAudioFormat::Pcm, 8) => {
            for i in 0..aligned_samples {
                output[i] = (raw[i] as f32 - 128.0) / 128.0;
            }
        }
        (WavAudioFormat::Pcm, 16) => {
            for i in 0..aligned_samples {
                let s = i16::from_le_bytes([raw[i * 2], raw[i * 2 + 1]]);
                output[i] = s as f32 / 32768.0;
            }
        }
        (WavAudioFormat::Pcm, 24) => {
            for i in 0..aligned_samples {
                let b0 = raw[i * 3] as i32;
                let b1 = (raw[i * 3 + 1] as i32) << 8;
                let b2 = ((raw[i * 3 + 2] as i8) as i32) << 16;
                output[i] = (b0 | b1 | b2) as f32 / 8388608.0;
            }
        }
        (WavAudioFormat::Pcm, 32) => {
            for i in 0..aligned_samples {
                let v = i32::from_le_bytes([
                    raw[i * 4],
                    raw[i * 4 + 1],
                    raw[i * 4 + 2],
                    raw[i * 4 + 3],
                ]);
                output[i] = v as f32 / 2147483648.0;
            }
        }
        (WavAudioFormat::IeeeFloat, 32) => {
            for i in 0..aligned_samples {
                let v = f32::from_le_bytes([
                    raw[i * 4],
                    raw[i * 4 + 1],
                    raw[i * 4 + 2],
                    raw[i * 4 + 3],
                ]);
                output[i] = if v.is_finite() {
                    v.clamp(-1.0, 1.0)
                } else {
                    0.0
                };
            }
        }
        (WavAudioFormat::IeeeFloat, 64) => {
            for i in 0..aligned_samples {
                let v = f64::from_le_bytes([
                    raw[i * 8],
                    raw[i * 8 + 1],
                    raw[i * 8 + 2],
                    raw[i * 8 + 3],
                    raw[i * 8 + 4],
                    raw[i * 8 + 5],
                    raw[i * 8 + 6],
                    raw[i * 8 + 7],
                ]);
                output[i] = if v.is_finite() {
                    v.clamp(-1.0, 1.0) as f32
                } else {
                    0.0
                };
            }
        }
        _ => {
            return Err(WavError::UnsupportedFormat(format!(
                "{format:?} ({bits_per_sample}-bit)"
            )));
        }
    }

    Ok(output)
}

fn downmix_to_mono(interleaved: &[f32], channels: u16) -> Vec<f32> {
    if channels <= 1 {
        return interleaved.to_vec();
    }
    let ch = channels as usize;
    let frames = interleaved.len() / ch;
    let inv = 1.0 / ch as f32;
    let mut mono = Vec::with_capacity(frames);
    for f in 0..frames {
        let base = f * ch;
        let mut sum = 0.0f32;
        for c in 0..ch {
            sum += interleaved[base + c];
        }
        mono.push(sum * inv);
    }
    mono
}

fn resample_lanczos3(input: &[f32], src_rate: u32, dst_rate: u32) -> Vec<f32> {
    if input.is_empty() || src_rate == 0 || dst_rate == 0 {
        return Vec::new();
    }
    if src_rate == dst_rate {
        return input.to_vec();
    }

    let ratio = dst_rate as f64 / src_rate as f64;
    let out_len = ((input.len() as f64 * ratio).round() as usize).max(1);
    let mut output = vec![0.0f32; out_len];

    const A: f64 = 3.0;
    let filter_scale = if ratio < 1.0 { ratio } else { 1.0 };
    let support = A / filter_scale;

    for (i, slot) in output.iter_mut().enumerate() {
        let src_pos = i as f64 / ratio;
        let left = ((src_pos - support).floor() as isize).max(0) as usize;
        let right = ((src_pos + support).ceil() as isize).min(input.len() as isize - 1) as usize;

        let mut sum = 0.0f64;
        let mut weight_sum = 0.0f64;
        for (j, &sample) in input.iter().enumerate().take(right + 1).skip(left) {
            let x = (src_pos - j as f64) * filter_scale;
            let w = lanczos_kernel(x, A);
            sum += sample as f64 * w;
            weight_sum += w;
        }
        *slot = if weight_sum > 1e-12 {
            (sum / weight_sum).clamp(-1.0, 1.0) as f32
        } else {
            0.0
        };
    }

    output
}

fn lanczos_kernel(x: f64, a: f64) -> f64 {
    let ax = x.abs();
    if ax < 1e-9 {
        return 1.0;
    }
    if ax >= a {
        return 0.0;
    }
    let pix = std::f64::consts::PI * ax;
    (pix.sin() / pix) * ((pix / a).sin() / (pix / a))
}

fn pad_or_trim_samples(samples: &[f32], target_len: usize, sample_rate: u32) -> Vec<f32> {
    if samples.len() == target_len {
        return samples.to_vec();
    }
    let mut aligned = vec![0.0f32; target_len];
    let copy_len = samples.len().min(target_len);
    aligned[..copy_len].copy_from_slice(&samples[..copy_len]);

    if samples.len() > target_len {
        let fade_samples = target_len.min(((sample_rate / 500) as usize).max(8));
        let start = target_len - fade_samples;
        for i in 0..fade_samples {
            let t = (i + 1) as f32 / fade_samples as f32;
            let gain = 0.5 * (1.0 + (std::f32::consts::PI * t).cos());
            aligned[start + i] *= gain;
        }
    }
    aligned
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resamples_pcm16_scales_cue_and_vdat_timestamps() {
        let vdat = b"VERSION 1.0\nPLAINTEXT\n{\nhello\n}\nWORDS\n{\nWORD hello 0.100 0.900\n{\n104 hh 0.100 0.400 1.0\n105 eh 0.400 0.900 1.0\n}\n}\nEMPHASIS\n{\n0.500 0.8\n}\n";
        let cue = WavCuePoint {
            id: 1,
            position: 24000,
            data_chunk_id: u32::from_le_bytes(*b"data"),
            chunk_start: 0,
            block_start: 0,
            sample_offset: 24000,
        };
        // 1 second of 48kHz sine wave
        let samples: Vec<f32> = (0..48000)
            .map(|i| (2.0 * std::f32::consts::PI * 440.0 * i as f32 / 48000.0).sin() * 0.5)
            .collect();
        let (wav_bytes, _, _) =
            WavVdatCodec::encode_pcm16_mono_wav(&samples, 48000, Some(vdat), Some(&[cue]));
        let parsed = WavVdatCodec::parse(&wav_bytes).unwrap();
        assert_eq!(parsed.sample_rate, 48000);
        assert!(parsed.has_vdat());
        assert_eq!(parsed.cue_points.len(), 1);

        let opts = WavConversionOptions {
            target_sample_rate: 22050,
            duration_align_mode: VoiceDurationAlignMode::TimeScaleVdat,
            reference_duration_seconds: Some(2.0), // 2.0s ref -> 1.0s clip scales VDAT by 0.5x
            ..Default::default()
        };
        let converted = WavVdatCodec::convert_for_l4d2(&parsed, &opts);
        assert_eq!(converted.sample_rate, 22050);
        assert_eq!(converted.sample_count, 22050);
        assert_eq!(converted.vdat_phoneme_count, 2);
        assert!((converted.loop_start_sample - 11025).abs() <= 1);

        let scaled_text =
            String::from_utf8_lossy(converted.preserved_vdat_chunk.as_deref().unwrap());
        assert!(scaled_text.contains("WORD hello 0.050 0.450"));
        assert!(scaled_text.contains("0.250 0.8"));
    }
}
