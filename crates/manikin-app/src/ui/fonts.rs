//! Four-language (`en`, `zh-CN`, `zh-TW`, `ja`) Windows system font loader for `egui` 0.29.
//!
//! Loads crisp native system fonts from `%WINDIR%\Fonts\` (`C:\Windows\Fonts\` on Windows):
//! - Proportional Latin/Numerals: `segoeui.ttf`
//! - Monospace logs/paths: `consola.ttf`
//! - CJK glyph chain (TrueType Collection face index 0 with single-file fallbacks):
//!   - Simplified Chinese (`zh-CN`): `msyh.ttc` (fallback `simhei.ttf`)
//!   - Traditional Chinese (`zh-TW`): `msjh.ttc` (fallback `mingliub.ttc`)
//!   - Japanese (`ja`): `YuGothM.ttc` (fallbacks `meiryo.ttc`, `YuGothR.ttc`, `msgothic.ttc`)
//!
//! On language switches, the active language's CJK font is placed FIRST among the CJK fallback
//! fonts so Simplified Chinese, Traditional Chinese, and Japanese glyph variants render with
//! authentic regional forms and zero tofu `□`. Disk reads are cached in-process so hot-switching
//! UI language incurs zero repeated font I/O.

use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, OnceLock};

use egui::{FontData, FontDefinitions, FontFamily};
use manikin_i18n::{ResolvedLanguage, UiLanguage};

/// Canonical font key for the Latin proportional UI face (`segoeui.ttf`).
pub const FONT_KEY_LATIN: &str = "klab_segoe_ui";
/// Canonical font key for the monospace UI face (`consola.ttf`).
pub const FONT_KEY_MONO: &str = "klab_consolas";
/// Canonical font key for Simplified Chinese (`msyh.ttc` / `simhei.ttf`).
pub const FONT_KEY_ZH_CN: &str = "klab_cjk_zh_cn";
/// Canonical font key for Traditional Chinese (`msjh.ttc` / `mingliub.ttc`).
pub const FONT_KEY_ZH_TW: &str = "klab_cjk_zh_tw";
/// Canonical font key for Japanese (`YuGothM.ttc` / `meiryo.ttc` / `msgothic.ttc`).
pub const FONT_KEY_JA: &str = "klab_cjk_ja";

#[derive(Clone)]
struct CachedFontEntry {
    bytes: Arc<Vec<u8>>,
    index: u32,
}

static FONT_FILE_CACHE: OnceLock<Mutex<HashMap<PathBuf, Option<CachedFontEntry>>>> =
    OnceLock::new();

fn font_cache() -> &'static Mutex<HashMap<PathBuf, Option<CachedFontEntry>>> {
    FONT_FILE_CACHE.get_or_init(|| Mutex::new(HashMap::new()))
}

/// Validates that `bytes` represent a readable TrueType/OpenType font (`.ttf`/`.otf`) or
/// TrueType Collection (`.ttc`) containing at least `index + 1` faces with an in-bounds face
/// table directory, preventing runtime panics inside `egui` / `ab_glyph`.
pub fn validate_font_data(bytes: &[u8], index: u32) -> bool {
    if bytes.len() < 12 {
        return false;
    }
    let face_off = match &bytes[0..4] {
        // Single-face TrueType / OpenType / Apple TrueType
        b"\x00\x01\x00\x00" | b"OTTO" | b"true" | b"typ1" => {
            if index != 0 {
                return false;
            }
            0usize
        }
        // TrueType Collection (`.ttc`)
        b"ttcf" => {
            let num_fonts = u32::from_be_bytes([bytes[8], bytes[9], bytes[10], bytes[11]]);
            if num_fonts == 0 || index >= num_fonts {
                return false;
            }
            let offset_pos = 12usize.saturating_add((index as usize).saturating_mul(4));
            let Some(off_slice) = bytes.get(offset_pos..offset_pos + 4) else {
                return false;
            };
            u32::from_be_bytes([off_slice[0], off_slice[1], off_slice[2], off_slice[3]]) as usize
        }
        _ => return false,
    };

    let Some(header) = bytes.get(face_off..face_off + 12) else {
        return false;
    };
    if !matches!(
        &header[0..4],
        b"\x00\x01\x00\x00" | b"OTTO" | b"true" | b"typ1"
    ) {
        return false;
    }
    let num_tables = u16::from_be_bytes([header[4], header[5]]) as usize;
    if num_tables == 0 {
        return false;
    }
    let dir_end = face_off.saturating_add(12).saturating_add(num_tables * 16);
    if dir_end > bytes.len() {
        return false;
    }
    for i in 0..num_tables {
        let rec = &bytes[face_off + 12 + i * 16..face_off + 12 + (i + 1) * 16];
        let tbl_off = u32::from_be_bytes([rec[8], rec[9], rec[10], rec[11]]) as usize;
        let tbl_len = u32::from_be_bytes([rec[12], rec[13], rec[14], rec[15]]) as usize;
        if tbl_off.checked_add(tbl_len).is_none_or(|end| end > bytes.len()) {
            return false;
        }
    }
    true
}

/// Resolves the OS system font directory (`%WINDIR%\Fonts` on Windows, `/System/Library/Fonts`
/// on macOS; `None` on other platforms so builds fall back cleanly to embedded defaults).
pub fn default_system_font_dir() -> Option<PathBuf> {
    #[cfg(target_os = "windows")]
    {
        if let Ok(windir) = std::env::var("WINDIR") {
            let candidate = PathBuf::from(windir).join("Fonts");
            if candidate.is_dir() {
                return Some(candidate);
            }
        }
        let fallback = PathBuf::from(r"C:\Windows\Fonts");
        if fallback.is_dir() {
            return Some(fallback);
        }
        None
    }
    #[cfg(target_os = "macos")]
    {
        let mac_fonts = PathBuf::from("/System/Library/Fonts");
        if mac_fonts.is_dir() {
            return Some(mac_fonts);
        }
        None
    }
    #[cfg(not(any(target_os = "windows", target_os = "macos")))]
    {
        None
    }
}

/// Returns the ordered CJK font keys for a given resolved language, placing the active language's
/// native regional CJK font first.
pub const fn cjk_font_order_for_language(lang: ResolvedLanguage) -> [&'static str; 3] {
    match lang {
        ResolvedLanguage::ZhCn | ResolvedLanguage::En => {
            [FONT_KEY_ZH_CN, FONT_KEY_ZH_TW, FONT_KEY_JA]
        }
        ResolvedLanguage::ZhTw => [FONT_KEY_ZH_TW, FONT_KEY_ZH_CN, FONT_KEY_JA],
        ResolvedLanguage::Ja => [FONT_KEY_JA, FONT_KEY_ZH_CN, FONT_KEY_ZH_TW],
    }
}

/// Builds 4-language [`egui::FontDefinitions`] from the host OS font directory (`%WINDIR%\Fonts\`
/// on Windows, graceful embedded defaults otherwise), ordering CJK faces for `lang`.
pub fn load_studio_fonts_for_language(lang: UiLanguage) -> FontDefinitions {
    let dir = default_system_font_dir();
    load_studio_fonts_from_dir(lang, dir.as_deref())
}

/// Builds 4-language [`egui::FontDefinitions`] reading system fonts from `font_dir` (when `Some`)
/// and retaining `egui`'s embedded default fonts at the tail of each fallback chain.
pub fn load_studio_fonts_from_dir(
    lang: UiLanguage,
    font_dir: Option<&Path>,
) -> FontDefinitions {
    let resolved = lang.resolve();
    let mut defs = FontDefinitions::default();

    let Some(dir) = font_dir.filter(|p| p.is_dir()) else {
        return defs;
    };

    let latin_loaded = try_insert_first_valid(
        &mut defs,
        dir,
        FONT_KEY_LATIN,
        &[
            ("segoeui.ttf", 0),
            ("arial.ttf", 0),
            ("Supplemental/Arial.ttf", 0),
        ],
    );
    let mono_loaded = try_insert_first_valid(
        &mut defs,
        dir,
        FONT_KEY_MONO,
        &[("consola.ttf", 0), ("lucon.ttf", 0), ("Menlo.ttc", 0)],
    );
    let zh_cn_loaded = try_insert_first_valid(
        &mut defs,
        dir,
        FONT_KEY_ZH_CN,
        &[
            ("msyh.ttc", 0),
            ("msyh.ttf", 0),
            ("simhei.ttf", 0),
            ("STHeiti Medium.ttc", 0),
            ("Hiragino Sans GB.ttc", 0),
        ],
    );
    let zh_tw_loaded = try_insert_first_valid(
        &mut defs,
        dir,
        FONT_KEY_ZH_TW,
        &[
            ("msjh.ttc", 0),
            ("msjh.ttf", 0),
            ("mingliub.ttc", 0),
            ("STHeiti Light.ttc", 0),
            ("STHeiti Medium.ttc", 0),
        ],
    );
    let ja_loaded = try_insert_first_valid(
        &mut defs,
        dir,
        FONT_KEY_JA,
        &[
            ("YuGothM.ttc", 0),
            ("meiryo.ttc", 0),
            ("YuGothR.ttc", 0),
            ("msgothic.ttc", 0),
            ("Hiragino Sans GB.ttc", 0),
            ("STHeiti Medium.ttc", 0),
        ],
    );

    let is_loaded = |key: &str| match key {
        FONT_KEY_ZH_CN => zh_cn_loaded,
        FONT_KEY_ZH_TW => zh_tw_loaded,
        FONT_KEY_JA => ja_loaded,
        _ => false,
    };

    let ordered_cjk: Vec<String> = cjk_font_order_for_language(resolved)
        .into_iter()
        .filter(|k| is_loaded(k))
        .map(str::to_owned)
        .collect();

    // Proportional family: Segoe UI -> active-language CJK chain -> egui embedded fallbacks
    if let Some(prop_list) = defs.families.get_mut(&FontFamily::Proportional) {
        let mut prefix = Vec::with_capacity(1 + ordered_cjk.len());
        if latin_loaded {
            prefix.push(FONT_KEY_LATIN.to_owned());
        }
        prefix.extend(ordered_cjk.iter().cloned());
        if !prefix.is_empty() {
            let tail = std::mem::take(prop_list);
            *prop_list = prefix;
            prop_list.extend(tail);
        }
    }

    // Monospace family: Consolas -> active-language CJK chain -> egui embedded fallbacks
    if let Some(mono_list) = defs.families.get_mut(&FontFamily::Monospace) {
        let mut prefix = Vec::with_capacity(1 + ordered_cjk.len());
        if mono_loaded {
            prefix.push(FONT_KEY_MONO.to_owned());
        }
        prefix.extend(ordered_cjk);
        if !prefix.is_empty() {
            let tail = std::mem::take(mono_list);
            *mono_list = prefix;
            mono_list.extend(tail);
        }
    }

    defs
}

/// Applies the 4-language studio font chain to an [`egui::Context`].
pub fn apply_studio_fonts(ctx: &egui::Context, lang: UiLanguage) {
    ctx.set_fonts(load_studio_fonts_for_language(lang));
}

fn try_insert_first_valid(
    defs: &mut FontDefinitions,
    dir: &Path,
    font_key: &str,
    candidates: &[(&str, u32)],
) -> bool {
    for &(file_name, face_index) in candidates {
        let Some(path) = resolve_font_file_case_insensitive(dir, file_name) else {
            continue;
        };
        if let Some(entry) = load_cached_font_entry(&path, face_index) {
            let mut font_data = FontData::from_owned((*entry.bytes).clone());
            font_data.index = entry.index;
            defs.font_data.insert(font_key.to_owned(), font_data);
            return true;
        }
    }
    false
}

fn resolve_font_file_case_insensitive(dir: &Path, file_name: &str) -> Option<PathBuf> {
    let direct = dir.join(file_name);
    if direct.is_file() {
        return Some(direct);
    }
    let lower = dir.join(file_name.to_ascii_lowercase());
    if lower.is_file() {
        return Some(lower);
    }
    // Scan directory entries only when direct/lowercase misses (e.g. mixed-case Linux/macOS test dirs).
    let entries = fs::read_dir(dir).ok()?;
    for entry in entries.flatten() {
        if entry.file_name().to_string_lossy().eq_ignore_ascii_case(file_name) {
            let p = entry.path();
            if p.is_file() {
                return Some(p);
            }
        }
    }
    None
}

fn load_cached_font_entry(path: &Path, face_index: u32) -> Option<CachedFontEntry> {
    let key = path.to_path_buf();
    if let Ok(guard) = font_cache().lock() {
        if let Some(cached) = guard.get(&key) {
            return cached.clone();
        }
    }

    let bytes = fs::read(path).ok()?;
    let entry = if validate_font_data(&bytes, face_index) {
        Some(CachedFontEntry {
            bytes: Arc::new(bytes),
            index: face_index,
        })
    } else {
        None
    };

    if let Ok(mut guard) = font_cache().lock() {
        guard.insert(key, entry.clone());
    }
    entry
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn make_temp_font_dir(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!(
            "manikin_fonts_test_{tag}_{}_{nanos}",
            std::process::id()
        ));
        fs::create_dir_all(&dir).expect("create temp font dir");
        dir
    }

    /// Spec-compliant single-face TrueType Collection (`.ttc`) wrapping a TTF slice at index 0,
    /// relocating all sfnt table directory offsets by the 16-byte TTC header size.
    fn wrap_ttf_as_single_face_ttc(ttf_bytes: &[u8]) -> Vec<u8> {
        let header_size: u32 = 16; // "ttcf"(4) + version(4) + numFonts(4) + offset[0](4)
        let mut ttc = Vec::with_capacity(header_size as usize + ttf_bytes.len());
        ttc.extend_from_slice(b"ttcf");
        ttc.extend_from_slice(&0x0001_0000u32.to_be_bytes());
        ttc.extend_from_slice(&1u32.to_be_bytes());
        ttc.extend_from_slice(&header_size.to_be_bytes());
        ttc.extend_from_slice(ttf_bytes);

        let face_off = header_size as usize;
        let num_tables = u16::from_be_bytes([ttc[face_off + 4], ttc[face_off + 5]]) as usize;
        for i in 0..num_tables {
            let off_pos = face_off + 12 + i * 16 + 8;
            let old_off = u32::from_be_bytes([
                ttc[off_pos],
                ttc[off_pos + 1],
                ttc[off_pos + 2],
                ttc[off_pos + 3],
            ]);
            let new_off = old_off + header_size;
            ttc[off_pos..off_pos + 4].copy_from_slice(&new_off.to_be_bytes());
        }
        ttc
    }

    #[test]
    fn validate_font_data_accepts_ttf_and_ttc_and_rejects_corrupt_data() {
        let defaults = FontDefinitions::default();
        let embedded_ttf = defaults
            .font_data
            .values()
            .next()
            .expect("egui default font present");
        let raw_ttf = embedded_ttf.font.as_ref();

        assert!(validate_font_data(raw_ttf, 0));
        assert!(!validate_font_data(raw_ttf, 1));

        let ttc = wrap_ttf_as_single_face_ttc(raw_ttf);
        assert!(validate_font_data(&ttc, 0));
        assert!(!validate_font_data(&ttc, 1));

        assert!(!validate_font_data(b"not a font", 0));
        assert!(!validate_font_data(b"ttcf\x00\x01\x00\x00\x00\x00\x00\x00", 0));
    }

    #[test]
    fn four_language_font_definitions_order_active_cjk_first_and_render_without_panic() {
        let defaults = FontDefinitions::default();
        let raw_ttf = defaults
            .font_data
            .values()
            .next()
            .expect("egui embedded font")
            .font
            .as_ref();
        let valid_ttc = wrap_ttf_as_single_face_ttc(raw_ttf);

        let dir = make_temp_font_dir("ordering");
        fs::write(dir.join("segoeui.ttf"), raw_ttf).unwrap();
        fs::write(dir.join("consola.ttf"), raw_ttf).unwrap();
        fs::write(dir.join("msyh.ttc"), &valid_ttc).unwrap();
        fs::write(dir.join("msjh.ttc"), &valid_ttc).unwrap();
        fs::write(dir.join("YuGothM.ttc"), &valid_ttc).unwrap();

        let cases = [
            (
                UiLanguage::En,
                [FONT_KEY_LATIN, FONT_KEY_ZH_CN, FONT_KEY_ZH_TW, FONT_KEY_JA],
            ),
            (
                UiLanguage::ZhCn,
                [FONT_KEY_LATIN, FONT_KEY_ZH_CN, FONT_KEY_ZH_TW, FONT_KEY_JA],
            ),
            (
                UiLanguage::ZhTw,
                [FONT_KEY_LATIN, FONT_KEY_ZH_TW, FONT_KEY_ZH_CN, FONT_KEY_JA],
            ),
            (
                UiLanguage::Ja,
                [FONT_KEY_LATIN, FONT_KEY_JA, FONT_KEY_ZH_CN, FONT_KEY_ZH_TW],
            ),
        ];

        for (lang, expected_prefix) in cases {
            let defs = load_studio_fonts_from_dir(lang, Some(&dir));
            let prop = &defs.families[&FontFamily::Proportional];
            let actual_prefix: Vec<&str> = prop.iter().take(4).map(String::as_str).collect();
            assert_eq!(actual_prefix, expected_prefix, "Proportional order for {lang:?}");

            let mono = &defs.families[&FontFamily::Monospace];
            assert_eq!(mono[0], FONT_KEY_MONO);
            assert_eq!(mono[1], expected_prefix[1], "Monospace active CJK for {lang:?}");

            // Verify egui/ab_glyph parses every loaded font (including .ttc index 0) cleanly.
            let ctx = egui::Context::default();
            ctx.set_fonts(defs);
            let output = ctx.run(egui::RawInput::default(), |ui_ctx| {
                egui::CentralPanel::default().show(ui_ctx, |ui| {
                    ui.label("Manikin Studio 简体中文 繁體中文 日本語");
                });
            });
            assert!(!output.shapes.is_empty());
        }

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn graceful_fallback_when_font_dir_missing() {
        let defs = load_studio_fonts_from_dir(UiLanguage::ZhCn, None);
        assert!(!defs.families[&FontFamily::Proportional].is_empty());
        assert!(!defs.families[&FontFamily::Monospace].is_empty());
    }
}
