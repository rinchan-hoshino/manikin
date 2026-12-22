//! VPK filename formatting, addons installation, `addonlist.txt` updating, directory staging,
//! and preset voice pack resolution/staging/standalone VPK building for [`super::ManikinConverter`].

use crate::audio::custom_voice::{
    build_custom_voice_pack_from_folder, CustomVoiceError, CustomVoiceFolderScan,
};
use crate::audio::sound_cache::SourceSoundCacheCodec;
use crate::audio::voice_catalog::{CatalogPackEntry, VoicePresetCatalog};
use crate::audio::voice_pack_builder::{
    SurvivorVoicePackBuilder, VoiceClipInput, VoicePackBuildOptions, VoicePackBuildResult,
    VoicePackError,
};
use crate::compiler::steam_locator::SteamLocator;
use crate::embedded::SurvivorCatalog;
use crate::formats::vpk_writer::{VpkFileEntry, VpkWriter};
use crate::models::{SurvivorId, VoicePresetId};
use manikin_i18n::{tr, tr_fmt, ResolvedLanguage, TrKey};
use once_cell::sync::Lazy;
use regex::Regex;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

/// Maximum UTF-8 byte budget for L4D2 addon `.vpk` filenames (safe inside Source's `char[64]`).
pub const MAX_ADDON_VPK_FILE_NAME_BYTES: usize = 60;

static LEGACY_GUID_ADDON_VPK_REGEX: Lazy<Regex> = Lazy::new(|| {
    Regex::new(r"(?i)^manikin_[0-9a-f]{32}_.+\.vpk$").expect("valid legacy guid regex")
});

static KEY_VALUES_PAIR_REGEX: Lazy<Regex> =
    Lazy::new(|| Regex::new(r#"^\s*"([^"]+)"\s+"([^"]*)"\s*$"#).expect("valid kv pair regex"));

/// Unified VPK filename formatter used by single-survivor, 8-pack, and roster batch export.
///
/// Preserves Unicode letters/digits (including CJK), original case, author prefixes,
/// underscores, and hyphens, formats as `{CleanOriginalName}_{survivorLower}.vpk`, and stays
/// strictly within Source Engine's 60 UTF-8 byte filename budget via char-boundary-safe truncation.
pub fn build_addon_vpk_file_name(
    raw_name: Option<&str>,
    survivor: SurvivorId,
    fallback_scene_name: Option<&str>,
) -> String {
    let surv_info = SurvivorCatalog::get(survivor);
    let survivor_lower = surv_info.display_name.to_ascii_lowercase();
    let codename_lower = surv_info.codename.to_ascii_lowercase();
    let suffix = format!("_{survivor_lower}.vpk");

    let mut stem = clean_original_vpk_stem(raw_name, &survivor_lower, &codename_lower);
    if stem.is_empty() {
        stem = clean_original_vpk_stem(fallback_scene_name, &survivor_lower, &codename_lower);
    }
    if stem.is_empty() {
        stem = "Manikin".to_owned();
    }

    let suffix_bytes = suffix.len();
    let max_stem_bytes = MAX_ADDON_VPK_FILE_NAME_BYTES
        .saturating_sub(suffix_bytes)
        .max(1);

    if stem.len() > max_stem_bytes {
        let hash_source = raw_name
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .or_else(|| fallback_scene_name.map(str::trim).filter(|s| !s.is_empty()))
            .unwrap_or(&stem);
        let hash_full = compute_deterministic_hex_hash(hash_source);
        let hash4 = &hash_full[..4];
        let head_max_bytes = max_stem_bytes.saturating_sub(5); // "_xxxx" = 5 ASCII bytes
        let head = truncate_utf8_by_char(&stem, head_max_bytes)
            .trim_end_matches(['_', '.', '-'])
            .to_owned();
        stem = if head.is_empty() {
            hash4.to_owned()
        } else {
            format!("{head}_{hash4}")
        };
    }

    format!("{stem}{suffix}")
}

/// Sanitizes a base filename (without survivor suffix or `.vpk` extension).
pub fn sanitize_base_file_name(base_file_name: Option<&str>, fallback_avatar_name: &str) -> String {
    let mut stem = clean_original_vpk_stem(base_file_name, "", "");
    if stem.is_empty() {
        stem = clean_original_vpk_stem(Some(fallback_avatar_name), "", "");
    }
    if stem.is_empty() {
        "Manikin".to_owned()
    } else {
        stem
    }
}

/// Cleans an input avatar/addon name into a safe VPK filename stem.
pub fn clean_original_vpk_stem(
    input: Option<&str>,
    survivor_lower: &str,
    codename_lower: &str,
) -> String {
    let Some(raw) = input else {
        return String::new();
    };
    let mut s = raw.trim().to_owned();
    if s.is_empty() {
        return String::new();
    }

    // Strip trailing .vpk / _8pack / -8pack suffixes (case-insensitive)
    loop {
        let lower = s.to_ascii_lowercase();
        if lower.ends_with(".vpk") {
            let new_len = s.len() - 4;
            s.truncate(new_len);
            s = s.trim_end().to_owned();
        } else if lower.ends_with("_8pack") || lower.ends_with("-8pack") {
            let new_len = s.len() - 6;
            s.truncate(new_len);
            s = s.trim_end().to_owned();
        } else {
            break;
        }
    }

    // Strip only legacy auto-generated "manikin_{survivor}_" prefix
    if !survivor_lower.is_empty() {
        let legacy_prefix = format!("manikin_{survivor_lower}_");
        if s.len() > legacy_prefix.len()
            && s.to_ascii_lowercase().starts_with(&legacy_prefix)
        {
            s = s[legacy_prefix.len()..]
                .trim_start_matches(['_', '-', ' '])
                .to_owned();
        }

        let mut duplicate_trailers = vec![
            format!(" ({survivor_lower})"),
            format!("({survivor_lower})"),
            format!("_{survivor_lower}"),
            format!("-{survivor_lower}"),
        ];
        if !codename_lower.is_empty() {
            duplicate_trailers.push(format!(" ({codename_lower})"));
            duplicate_trailers.push(format!("({codename_lower})"));
            duplicate_trailers.push(format!("_{codename_lower}"));
            duplicate_trailers.push(format!("-{codename_lower}"));
        }

        loop {
            let lower = s.to_ascii_lowercase();
            let mut stripped = false;
            for trailer in &duplicate_trailers {
                if s.len() > trailer.len() && lower.ends_with(trailer.as_str()) {
                    let new_len = s.len() - trailer.len();
                    s.truncate(new_len);
                    s = s.trim_end().to_owned();
                    stripped = true;
                    break;
                }
            }
            if !stripped {
                break;
            }
        }
    }

    let mut out = String::with_capacity(s.len());
    let mut prev_underscore = false;
    for ch in s.chars() {
        if (ch as u32) < 0x20 {
            continue;
        }
        if ch.is_alphanumeric() {
            out.push(ch);
            prev_underscore = false;
        } else if ch == '-' {
            out.push('-');
            prev_underscore = false;
        } else if ch == '_' || ch.is_whitespace() || ch == '.' || ch == '/' || ch == '\\' {
            if !prev_underscore && !out.is_empty() {
                out.push('_');
                prev_underscore = true;
            }
        }
    }

    while out.contains("__") {
        out = out.replace("__", "_");
    }

    out.trim_matches(['_', '.', '-']).to_owned()
}

fn truncate_utf8_by_char(text: &str, max_utf8_bytes: usize) -> &str {
    if text.is_empty() || max_utf8_bytes == 0 {
        return "";
    }
    if text.len() <= max_utf8_bytes {
        return text;
    }
    let mut end = 0usize;
    for (idx, ch) in text.char_indices() {
        let next = idx + ch.len_utf8();
        if next > max_utf8_bytes {
            break;
        }
        end = next;
    }
    &text[..end]
}

fn compute_deterministic_hex_hash(input: &str) -> String {
    let digest = Sha256::digest(input.as_bytes());
    let mut hex = String::with_capacity(digest.len() * 2);
    for b in digest {
        use std::fmt::Write as _;
        let _ = write!(&mut hex, "{b:02x}");
    }
    hex
}

/// Copies a compiled `.vpk` into Left 4 Dead 2's `left4dead2/addons/` directory and pins it
/// at the top of `left4dead2/addonlist.txt` (if present).
pub fn install_vpk_to_addons(
    vpk_path: &Path,
    custom_l4d2_root: Option<&str>,
    overwrite: bool,
    lang: ResolvedLanguage,
) -> Result<PathBuf, String> {
    if !vpk_path.is_file() {
        return Err(format!("VPK file not found: {}", vpk_path.display()));
    }

    let env = SteamLocator::locate(custom_l4d2_root.map(Path::new), None);
    let Some(addons_dir_str) = env.addons_dir.as_deref().filter(|s| !s.trim().is_empty()) else {
        return Err(tr(lang, TrKey::ConvErrAddonsDirNotFound).to_owned());
    };

    let addons_dir = PathBuf::from(addons_dir_str);
    fs::create_dir_all(&addons_dir).map_err(|e| {
        tr_fmt(
            lang,
            TrKey::ConvErrVpkInstallPermission,
            &[
                ("path", &addons_dir.display().to_string()),
                ("error", &e.to_string()),
            ],
        )
    })?;

    let file_name = vpk_path
        .file_name()
        .and_then(|n| n.to_str())
        .ok_or_else(|| format!("Invalid VPK filename: {}", vpk_path.display()))?;
    let dest_path = addons_dir.join(file_name);

    if !overwrite && dest_path.exists() {
        return Err(tr_fmt(
            lang,
            TrKey::ConvErrVpkInstallLocked,
            &[
                ("path", &dest_path.display().to_string()),
                ("error", "destination file already exists"),
            ],
        ));
    }

    if let Err(err) = fs::copy(vpk_path, &dest_path) {
        let key = if err.kind() == io::ErrorKind::PermissionDenied {
            TrKey::ConvErrVpkInstallPermission
        } else {
            TrKey::ConvErrVpkInstallLocked
        };
        return Err(tr_fmt(
            lang,
            key,
            &[
                ("path", &dest_path.display().to_string()),
                ("error", &err.to_string()),
            ],
        ));
    }

    if let Some(left4dead2_dir) = addons_dir.parent() {
        let _ = update_addon_list_txt(left4dead2_dir, file_name);
    }

    Ok(dest_path)
}

/// Updates `<L4D2>/left4dead2/addonlist.txt` if it already exists and is writable:
/// pins `vpk_file_name` at the top with `"1"` and strips obsolete 32-hex-GUID
/// `manikin_<32hex>_*.vpk` rows that exceed Source Engine's 64-byte filename buffer.
pub fn update_addon_list_txt(l4d2_left4dead2_dir: &Path, vpk_file_name: &str) -> bool {
    let clean_name = Path::new(vpk_file_name)
        .file_name()
        .and_then(|n| n.to_str())
        .map(str::trim)
        .unwrap_or("");
    if clean_name.is_empty() {
        return false;
    }

    let addon_list_path = l4d2_left4dead2_dir.join("addonlist.txt");
    if !addon_list_path.is_file() {
        return false;
    }

    let Ok(content) = fs::read_to_string(&addon_list_path) else {
        return false;
    };

    let mut preserved: Vec<(String, String)> = Vec::new();
    let mut seen: HashSet<String> = HashSet::new();

    preserved.push((clean_name.to_owned(), "1".to_owned()));
    seen.insert(clean_name.to_ascii_lowercase());

    for raw_line in content.lines() {
        let Some(caps) = KEY_VALUES_PAIR_REGEX.captures(raw_line) else {
            continue;
        };
        let key = caps.get(1).map(|m| m.as_str().trim()).unwrap_or("");
        let val = caps.get(2).map(|m| m.as_str().trim()).unwrap_or("");
        if key.is_empty() {
            continue;
        }
        if key.eq_ignore_ascii_case("AddonList") {
            continue;
        }
        if LEGACY_GUID_ADDON_VPK_REGEX.is_match(key) {
            continue;
        }
        if !seen.insert(key.to_ascii_lowercase()) {
            continue;
        }
        preserved.push((key.to_owned(), val.to_owned()));
    }

    let mut out = String::with_capacity(preserved.len() * 48 + 32);
    out.push_str("\"AddonList\"\n{\n");
    for (k, v) in &preserved {
        out.push('\t');
        out.push('"');
        out.push_str(k);
        out.push_str("\"\t\t\"");
        out.push_str(v);
        out.push_str("\"\n");
    }
    out.push_str("}\n");

    fs::write(&addon_list_path, out.as_bytes()).is_ok()
}

/// Recursively copies all files from `source_dir` into `dest_dir`, preserving subdirectories.
pub fn copy_directory_recursive(source_dir: &Path, dest_dir: &Path) -> io::Result<()> {
    if !source_dir.is_dir() {
        return Ok(());
    }
    fs::create_dir_all(dest_dir)?;
    for entry in fs::read_dir(source_dir)? {
        let entry = entry?;
        let src_path = entry.path();
        let dst_path = dest_dir.join(entry.file_name());
        if src_path.is_dir() {
            copy_directory_recursive(&src_path, &dst_path)?;
        } else if src_path.is_file() {
            if let Some(parent) = dst_path.parent() {
                fs::create_dir_all(parent)?;
            }
            fs::copy(&src_path, &dst_path)?;
        }
    }
    Ok(())
}

/// Ensures `addonContent_Sound 1` is declared inside an `addoninfo.txt` payload when a voice pack
/// is bundled alongside a character model.
pub fn inject_sound_content_flag(addon_info: &str) -> String {
    if addon_info
        .to_ascii_lowercase()
        .contains("addoncontent_sound")
    {
        return addon_info.to_owned();
    }

    if let Some(close_idx) = addon_info.rfind('}') {
        let mut out = String::with_capacity(addon_info.len() + 32);
        let head = &addon_info[..close_idx];
        out.push_str(head);
        if !head.ends_with('\n') {
            out.push('\n');
        }
        out.push_str("    addonContent_Sound 1\n");
        out.push_str(&addon_info[close_idx..]);
        out
    } else {
        let mut out = addon_info.to_owned();
        if !out.ends_with('\n') {
            out.push('\n');
        }
        out.push_str("    addonContent_Sound 1\n");
        out
    }
}

/// Resolved voice pack `.zip` payload loaded from cache or explicit override path.
#[derive(Debug, Clone)]
pub struct ResolvedVoicePack {
    pub pack_zip_path: PathBuf,
    pub pack_zip_bytes: Vec<u8>,
    pub catalog_entry: Option<CatalogPackEntry>,
}

/// Outcome of resolving a preset voice pack `.zip` from cache or override.
#[derive(Debug, Clone)]
pub enum VoicePackResolveOutcome {
    Resolved(ResolvedVoicePack),
    MissingCache {
        expected_path: PathBuf,
        download_url: String,
    },
    InvalidCache {
        path: PathBuf,
        error: String,
    },
    NotInCatalog {
        preset: VoicePresetId,
        survivor: SurvivorId,
    },
}

/// Environment variable pointing to a local directory containing pre-staged voice pack `.zip`
/// files (`<dir>/<fileName>` or `<dir>/packs/<fileName>`) for offline conversion and testing.
pub const ENV_VOICE_ASSET_DIR: &str = "MANIKIN_VOICE_ASSET_DIR";

/// Resolves a cached GitHub voice pack `.zip` (or explicit override path / `MANIKIN_VOICE_ASSET_DIR`)
/// and optionally verifies its exact byte length and SHA-256 hash against the embedded
/// [`VoicePresetCatalog`].
pub fn resolve_voice_pack_zip(
    survivor: SurvivorId,
    preset: VoicePresetId,
    voice_pack_zip_override: Option<&str>,
    voice_cache_dir_override: Option<&str>,
    verify_hash: bool,
) -> VoicePackResolveOutcome {
    let catalog = VoicePresetCatalog::embedded_catalog();
    let catalog_entry = VoicePresetCatalog::find_pack(catalog, preset, survivor).cloned();

    if let Some(override_path) = voice_pack_zip_override
        .map(str::trim)
        .filter(|s| !s.is_empty())
    {
        let path = PathBuf::from(override_path);
        if !path.is_file() {
            return VoicePackResolveOutcome::MissingCache {
                expected_path: path,
                download_url: catalog_entry
                    .as_ref()
                    .map(|e| e.download_url.clone())
                    .unwrap_or_default(),
            };
        }
        let bytes = match fs::read(&path) {
            Ok(b) => b,
            Err(e) => {
                return VoicePackResolveOutcome::InvalidCache {
                    path,
                    error: e.to_string(),
                };
            }
        };
        if verify_hash {
            if let Some(ref entry) = catalog_entry {
                if let Err(e) =
                    VoicePresetCatalog::verify_bytes(&bytes, entry.size_bytes, &entry.sha256)
                {
                    return VoicePackResolveOutcome::InvalidCache {
                        path,
                        error: e.to_string(),
                    };
                }
            }
        }
        return VoicePackResolveOutcome::Resolved(ResolvedVoicePack {
            pack_zip_path: path,
            pack_zip_bytes: bytes,
            catalog_entry,
        });
    }

    let Some(entry) = catalog_entry else {
        return VoicePackResolveOutcome::NotInCatalog { preset, survivor };
    };

    let explicit_cache_dir = voice_cache_dir_override
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(PathBuf::from);

    let resolved_path = if let Some(ref cache_dir) = explicit_cache_dir {
        let p = VoicePresetCatalog::cached_pack_path(cache_dir, &entry);
        if p.is_file() {
            Some(p)
        } else {
            None
        }
    } else {
        resolve_from_voice_asset_dir(&entry).or_else(|| {
            let default_dir = VoicePresetCatalog::default_cache_dir();
            let p = VoicePresetCatalog::cached_pack_path(&default_dir, &entry);
            p.is_file().then_some(p)
        })
    };

    let Some(cached_path) = resolved_path else {
        let fallback_dir = explicit_cache_dir.unwrap_or_else(VoicePresetCatalog::default_cache_dir);
        return VoicePackResolveOutcome::MissingCache {
            expected_path: VoicePresetCatalog::cached_pack_path(&fallback_dir, &entry),
            download_url: entry.download_url,
        };
    };

    let bytes = match fs::read(&cached_path) {
        Ok(b) => b,
        Err(e) => {
            return VoicePackResolveOutcome::InvalidCache {
                path: cached_path,
                error: e.to_string(),
            };
        }
    };

    if verify_hash {
        if let Err(e) = VoicePresetCatalog::verify_bytes(&bytes, entry.size_bytes, &entry.sha256) {
            return VoicePackResolveOutcome::InvalidCache {
                path: cached_path,
                error: e.to_string(),
            };
        }
    }

    VoicePackResolveOutcome::Resolved(ResolvedVoicePack {
        pack_zip_path: cached_path,
        pack_zip_bytes: bytes,
        catalog_entry: Some(entry),
    })
}

fn resolve_from_voice_asset_dir(entry: &CatalogPackEntry) -> Option<PathBuf> {
    let raw = std::env::var(ENV_VOICE_ASSET_DIR).ok()?;
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return None;
    }
    let dir = PathBuf::from(trimmed);
    for candidate in [
        dir.join(&entry.file_name),
        dir.join("packs").join(&entry.file_name),
    ] {
        if candidate.is_file() {
            return Some(candidate);
        }
    }
    None
}

/// Statistics returned after staging a voice pack into a VPK staging directory.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct StagedVoicePackResult {
    pub clip_count: usize,
    pub vdat_preserved_clip_count: usize,
}

/// Writes all entries from a built [`VoicePackBuildResult`] into `stage_dir`, merging with any
/// existing `sound/sound.cache` via [`SourceSoundCacheCodec::merge_binaries`].
pub fn stage_voice_pack_result_into_directory(
    stage_dir: &Path,
    built: &VoicePackBuildResult,
) -> Result<StagedVoicePackResult, VoicePackError> {
    for entry in &built.vpk_entries {
        let rel = entry.relative_path.replace('\\', "/");
        let rel_trimmed = rel.trim_start_matches('/');
        let dest = stage_dir.join(rel_trimmed);
        if let Some(parent) = dest.parent() {
            fs::create_dir_all(parent)
                .map_err(|e| VoicePackError::Zip(format!("Failed to create dir: {e}")))?;
        }

        if rel_trimmed.eq_ignore_ascii_case("sound/sound.cache") && dest.is_file() {
            let existing = fs::read(&dest)
                .map_err(|e| VoicePackError::Zip(format!("Failed to read sound.cache: {e}")))?;
            let merged = SourceSoundCacheCodec::merge_binaries(&existing, &entry.data)?;
            fs::write(&dest, merged)
                .map_err(|e| VoicePackError::Zip(format!("Failed to write sound.cache: {e}")))?;
        } else {
            fs::write(&dest, &entry.data)
                .map_err(|e| VoicePackError::Zip(format!("Failed to write voice entry: {e}")))?;
        }
    }

    Ok(StagedVoicePackResult {
        clip_count: built.manifest.total_clip_count,
        vdat_preserved_clip_count: built.vdat_preserved_clip_count,
    })
}

/// Unpacks a voice pack `.zip`, builds L4D2-compliant WAVs + `sound/sound.cache` v5 +
/// `voice_manifest.json`, and stages all entries into `stage_dir`, merging with any existing
/// `sound/sound.cache` via [`SourceSoundCacheCodec::merge_binaries`].
pub fn stage_voice_pack_into_directory(
    stage_dir: &Path,
    pack_zip_bytes: &[u8],
    survivor: SurvivorId,
    preset: VoicePresetId,
    build_options: &VoicePackBuildOptions,
) -> Result<StagedVoicePackResult, VoicePackError> {
    let built = SurvivorVoicePackBuilder::build_from_cached_pack_zip(
        pack_zip_bytes,
        survivor,
        preset,
        build_options,
    )?;
    stage_voice_pack_result_into_directory(stage_dir, &built)
}

/// Scans a user-selected custom voice folder, transcodes all matched audio clips to L4D2 WAV +
/// `sound/sound.cache` v5 + `voice_manifest.json`, and stages them into `stage_dir`.
pub fn stage_custom_voice_folder_into_directory(
    stage_dir: &Path,
    custom_voice_dir: &Path,
    survivor: SurvivorId,
    build_options: &VoicePackBuildOptions,
) -> Result<(CustomVoiceFolderScan, StagedVoicePackResult), CustomVoiceError> {
    let (scan, built) =
        build_custom_voice_pack_from_folder(custom_voice_dir, survivor, build_options)?;
    let staged = stage_voice_pack_result_into_directory(stage_dir, &built)?;
    Ok((scan, staged))
}

/// Report returned by standalone voice pack VPK export helpers.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct StandaloneVoiceVpkReport {
    pub success: bool,
    pub output_vpk_path: String,
    pub survivor: SurvivorId,
    pub preset: VoicePresetId,
    pub clip_count: usize,
    pub vdat_preserved_clip_count: usize,
    pub errors: Vec<String>,
}

/// Packs a standalone L4D2 voice-only `.vpk` from a cached GitHub voice pack `.zip` (or override).
#[allow(clippy::too_many_arguments)]
pub fn build_standalone_voice_vpk(
    survivor: SurvivorId,
    preset: VoicePresetId,
    output_vpk_path: &Path,
    title: Option<&str>,
    voice_pack_zip_override: Option<&str>,
    voice_cache_dir_override: Option<&str>,
    verify_hash: bool,
    build_options: &VoicePackBuildOptions,
    lang: ResolvedLanguage,
) -> StandaloneVoiceVpkReport {
    let mut report = StandaloneVoiceVpkReport {
        output_vpk_path: output_vpk_path.display().to_string(),
        survivor,
        preset,
        ..Default::default()
    };

    let resolved = match resolve_voice_pack_zip(
        survivor,
        preset,
        voice_pack_zip_override,
        voice_cache_dir_override,
        verify_hash,
    ) {
        VoicePackResolveOutcome::Resolved(r) => r,
        VoicePackResolveOutcome::MissingCache { expected_path, .. } => {
            report.errors.push(tr_fmt(
                lang,
                TrKey::ConvErrVoicePackNotFound,
                &[
                    ("preset", preset.as_str()),
                    ("survivor", SurvivorCatalog::get(survivor).display_name),
                    ("path", &expected_path.display().to_string()),
                ],
            ));
            return report;
        }
        VoicePackResolveOutcome::InvalidCache { path, error } => {
            report.errors.push(tr_fmt(
                lang,
                TrKey::ConvWarnVoicePackInvalidCache,
                &[("path", &path.display().to_string()), ("error", &error)],
            ));
            return report;
        }
        VoicePackResolveOutcome::NotInCatalog { .. } => {
            report.errors.push(tr_fmt(
                lang,
                TrKey::ConvErrVoicePackNotFound,
                &[
                    ("preset", preset.as_str()),
                    ("survivor", SurvivorCatalog::get(survivor).display_name),
                    ("path", "<catalog>"),
                ],
            ));
            return report;
        }
    };

    let built = match SurvivorVoicePackBuilder::build_from_cached_pack_zip(
        &resolved.pack_zip_bytes,
        survivor,
        preset,
        build_options,
    ) {
        Ok(b) => b,
        Err(e) => {
            report.errors.push(tr_fmt(
                lang,
                TrKey::ConvWarnVoicePackBuildFailed,
                &[
                    ("preset", preset.as_str()),
                    ("survivor", SurvivorCatalog::get(survivor).display_name),
                    ("error", &e.to_string()),
                ],
            ));
            return report;
        }
    };

    write_standalone_voice_entries(
        survivor,
        preset,
        output_vpk_path,
        title,
        &built.vpk_entries,
        built.manifest.total_clip_count,
        built.vdat_preserved_clip_count,
        &mut report,
    );
    report
}

/// Packs a standalone L4D2 voice-only `.vpk` from a user-selected custom voice folder.
pub fn build_standalone_custom_voice_vpk(
    survivor: SurvivorId,
    custom_voice_dir: &Path,
    output_vpk_path: &Path,
    title: Option<&str>,
    build_options: &VoicePackBuildOptions,
) -> StandaloneVoiceVpkReport {
    let mut report = StandaloneVoiceVpkReport {
        output_vpk_path: output_vpk_path.display().to_string(),
        survivor,
        preset: VoicePresetId::None,
        ..Default::default()
    };

    let (_scan, built) =
        match build_custom_voice_pack_from_folder(custom_voice_dir, survivor, build_options) {
            Ok(b) => b,
            Err(e) => {
                report.errors.push(e.to_string());
                return report;
            }
        };

    let folder_label = custom_voice_dir
        .file_name()
        .and_then(|n| n.to_str())
        .filter(|s| !s.trim().is_empty())
        .unwrap_or("Custom");
    let default_title = format!(
        "Manikin {} Voice ({})",
        folder_label,
        SurvivorCatalog::get(survivor).display_name
    );
    let effective_title = title
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .unwrap_or(&default_title);

    write_standalone_voice_entries(
        survivor,
        VoicePresetId::None,
        output_vpk_path,
        Some(effective_title),
        &built.vpk_entries,
        built.manifest.total_clip_count,
        built.vdat_preserved_clip_count,
        &mut report,
    );
    report
}

/// Packs a standalone L4D2 voice-only `.vpk` directly from raw [`VoiceClipInput`] slices.
pub fn build_standalone_voice_vpk_from_clips(
    survivor: SurvivorId,
    preset: VoicePresetId,
    clips: &[VoiceClipInput],
    output_vpk_path: &Path,
    title: Option<&str>,
    build_options: &VoicePackBuildOptions,
) -> StandaloneVoiceVpkReport {
    let mut report = StandaloneVoiceVpkReport {
        output_vpk_path: output_vpk_path.display().to_string(),
        survivor,
        preset,
        ..Default::default()
    };

    let built = match SurvivorVoicePackBuilder::build_voice_vpk_entries(
        survivor,
        preset,
        clips,
        build_options,
    ) {
        Ok(b) => b,
        Err(e) => {
            report.errors.push(e.to_string());
            return report;
        }
    };

    write_standalone_voice_entries(
        survivor,
        preset,
        output_vpk_path,
        title,
        &built.vpk_entries,
        built.manifest.total_clip_count,
        built.vdat_preserved_clip_count,
        &mut report,
    );
    report
}

#[allow(clippy::too_many_arguments)]
fn write_standalone_voice_entries(
    survivor: SurvivorId,
    preset: VoicePresetId,
    output_vpk_path: &Path,
    title: Option<&str>,
    voice_entries: &[crate::audio::voice_pack_builder::VoiceVpkEntry],
    clip_count: usize,
    vdat_preserved_clip_count: usize,
    report: &mut StandaloneVoiceVpkReport,
) {
    let surv_display = SurvivorCatalog::get(survivor).display_name;
    let preset_display = VoicePresetCatalog::embedded_catalog()
        .presets
        .iter()
        .find(|p| p.id.eq_ignore_ascii_case(preset.as_str()))
        .and_then(|p| p.display_names.get("en").map(String::as_str))
        .unwrap_or_else(|| preset.as_str());

    let effective_title = title
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(ToOwned::to_owned)
        .unwrap_or_else(|| format!("Manikin {preset_display} Voice ({surv_display})"));

    let addon_info =
        SurvivorVoicePackBuilder::build_voice_addon_info(&effective_title, survivor, preset_display);

    let mut vpk_files: Vec<VpkFileEntry> = Vec::with_capacity(voice_entries.len() + 1);
    for entry in voice_entries {
        vpk_files.push(VpkFileEntry::new(
            entry.relative_path.clone(),
            entry.data.clone(),
        ));
    }
    vpk_files.push(VpkFileEntry::new("addoninfo.txt", addon_info.into_bytes()));

    if let Err(e) = VpkWriter::write(&vpk_files, output_vpk_path) {
        report.errors.push(e.to_string());
        return;
    }

    report.success = true;
    report.clip_count = clip_count;
    report.vdat_preserved_clip_count = vdat_preserved_clip_count;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolve_voice_pack_zip_checks_manikin_voice_asset_dir_root_and_packs() {
        let prev = std::env::var(ENV_VOICE_ASSET_DIR).ok();
        let base = std::env::temp_dir().join(format!(
            "manikin_voice_asset_dir_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&base);

        // 1) Resolve from <dir>/packs/<entry.file_name>
        let packs_dir = base.join("packs");
        fs::create_dir_all(&packs_dir).expect("create packs dir");
        let packs_zip = packs_dir.join("soft_loli__teenangst.zip");
        fs::write(&packs_zip, b"PK\x03\x04packs_payload").expect("write packs zip");

        std::env::set_var(ENV_VOICE_ASSET_DIR, &base);
        let from_packs = resolve_voice_pack_zip(
            SurvivorId::Zoey,
            VoicePresetId::SoftLoli,
            None,
            None,
            false,
        );
        match from_packs {
            VoicePackResolveOutcome::Resolved(r) => {
                assert_eq!(r.pack_zip_path, packs_zip);
                assert_eq!(r.pack_zip_bytes, b"PK\x03\x04packs_payload");
            }
            other => panic!("Expected Resolved from packs/, got {other:?}"),
        }

        // 2) Direct <dir>/<entry.file_name> takes precedence over <dir>/packs/<entry.file_name>
        let root_zip = base.join("soft_loli__teenangst.zip");
        fs::write(&root_zip, b"PK\x03\x04root_payload").expect("write root zip");
        let from_root = resolve_voice_pack_zip(
            SurvivorId::Zoey,
            VoicePresetId::SoftLoli,
            None,
            None,
            false,
        );
        match from_root {
            VoicePackResolveOutcome::Resolved(r) => {
                assert_eq!(r.pack_zip_path, root_zip);
                assert_eq!(r.pack_zip_bytes, b"PK\x03\x04root_payload");
            }
            other => panic!("Expected Resolved from root dir, got {other:?}"),
        }

        // Restore env & clean up
        match prev {
            Some(v) => std::env::set_var(ENV_VOICE_ASSET_DIR, v),
            None => std::env::remove_var(ENV_VOICE_ASSET_DIR),
        }
        let _ = fs::remove_dir_all(&base);
    }
}
