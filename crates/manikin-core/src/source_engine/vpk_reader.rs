//! Lightweight read-only Valve VPK v1/v2 asset reader for loading official L4D2
//! animation (`.mdl`/`.ani`), weapon/viewmodel (`.mdl`/`.vvd`/`.dx90.vtx`), and
//! compiled survivor add-on packages directly from `_dir.vpk` / single-file `.vpk`
//! archives or loose directories without external tools.

use std::collections::HashMap;
use std::fs::{self, File};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::{Arc, RwLock};

use once_cell::sync::Lazy;

use super::SourceEngineError;

/// Valve VPK binary signature (`0x55AA1234`).
pub const VPK_SIGNATURE: u32 = 0x55AA_1234;
/// Archive index meaning payload lives inline after the directory tree inside the same `.vpk`.
pub const INLINE_ARCHIVE_INDEX: u16 = 0x7FFF;
/// Required 16-bit entry terminator (`0xFFFF`).
const ENTRY_TERMINATOR: u16 = 0xFFFF;
/// Safety upper bound on a single VPK entry allocation (512 MiB).
const MAX_SINGLE_ENTRY_BYTES: usize = 512 * 1024 * 1024;

/// Metadata for a single file entry inside a VPK directory tree.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VpkEntryInfo {
    pub crc: u32,
    pub archive_index: u16,
    pub entry_offset: u32,
    pub entry_length: u32,
    pub preload_bytes: Vec<u8>,
}

/// Parsed Valve VPK v1/v2 directory index supporting both file-backed archives
/// (single-file inline `0x7FFF` or multi-part `_dir.vpk` + `_000.vpk`.. chunks)
/// and in-memory single-file VPK buffers.
#[derive(Debug, Clone)]
pub struct VpkArchive {
    dir_vpk_path: Option<PathBuf>,
    in_memory_bytes: Option<Vec<u8>>,
    version: u32,
    data_section_start: u64,
    entries: HashMap<String, VpkEntryInfo>,
}

impl VpkArchive {
    /// Opens and parses a Valve VPK v1/v2 directory index from disk without loading payload bytes.
    pub fn open(dir_vpk_path: impl AsRef<Path>) -> Result<Self, SourceEngineError> {
        let path = dir_vpk_path.as_ref();
        let mut file = File::open(path)?;
        let file_len = file.metadata()?.len();
        if file_len < 12 {
            return Err(SourceEngineError::InvalidData(format!(
                "VPK file '{}' too small ({file_len} bytes)",
                path.display()
            )));
        }

        let mut head12 = [0u8; 12];
        file.read_exact(&mut head12)?;
        let signature = u32::from_le_bytes([head12[0], head12[1], head12[2], head12[3]]);
        if signature != VPK_SIGNATURE {
            return Err(SourceEngineError::InvalidData(format!(
                "Invalid VPK signature 0x{signature:08X}"
            )));
        }

        let version = u32::from_le_bytes([head12[4], head12[5], head12[6], head12[7]]);
        let tree_size = u32::from_le_bytes([head12[8], head12[9], head12[10], head12[11]]) as u64;

        let header_size: u64 = match version {
            1 => 12,
            2 => {
                if file_len < 28 {
                    return Err(SourceEngineError::InvalidData(
                        "VPK v2 file smaller than 28-byte header".to_owned(),
                    ));
                }
                let mut extra16 = [0u8; 16];
                file.read_exact(&mut extra16)?;
                28
            }
            other => {
                return Err(SourceEngineError::UnsupportedVersion(format!(
                    "Unsupported VPK version {other}"
                )));
            }
        };

        let data_section_start = header_size.checked_add(tree_size).ok_or_else(|| {
            SourceEngineError::BoundsOverflow("VPK header_size + tree_size overflow".to_owned())
        })?;
        if data_section_start > file_len {
            return Err(SourceEngineError::BoundsOverflow(format!(
                "VPK tree extends past EOF (data_start={data_section_start}, file_len={file_len})"
            )));
        }

        let tree_len = usize::try_from(tree_size).map_err(|_| {
            SourceEngineError::BoundsOverflow(format!("VPK tree_size {tree_size} exceeds usize"))
        })?;
        let mut tree_buf = vec![0u8; tree_len];
        file.read_exact(&mut tree_buf)?;

        let entries = parse_directory_tree(&tree_buf)?;
        Ok(Self {
            dir_vpk_path: Some(path.to_path_buf()),
            in_memory_bytes: None,
            version,
            data_section_start,
            entries,
        })
    }

    /// Parses a single-file VPK v1/v2 archive directly from an in-memory byte buffer.
    pub fn from_bytes(bytes: Vec<u8>) -> Result<Self, SourceEngineError> {
        if bytes.len() < 12 {
            return Err(SourceEngineError::InvalidData(format!(
                "VPK buffer too small ({} bytes)",
                bytes.len()
            )));
        }

        let signature = u32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]);
        if signature != VPK_SIGNATURE {
            return Err(SourceEngineError::InvalidData(format!(
                "Invalid VPK signature 0x{signature:08X}"
            )));
        }

        let version = u32::from_le_bytes([bytes[4], bytes[5], bytes[6], bytes[7]]);
        let tree_size = u32::from_le_bytes([bytes[8], bytes[9], bytes[10], bytes[11]]) as usize;
        let header_size: usize = match version {
            1 => 12,
            2 => {
                if bytes.len() < 28 {
                    return Err(SourceEngineError::InvalidData(
                        "VPK v2 buffer smaller than 28-byte header".to_owned(),
                    ));
                }
                28
            }
            other => {
                return Err(SourceEngineError::UnsupportedVersion(format!(
                    "Unsupported VPK version {other}"
                )));
            }
        };

        let data_section_start = header_size.checked_add(tree_size).ok_or_else(|| {
            SourceEngineError::BoundsOverflow("VPK header_size + tree_size overflow".to_owned())
        })?;
        if data_section_start > bytes.len() {
            return Err(SourceEngineError::BoundsOverflow(format!(
                "VPK tree extends past buffer end (data_start={data_section_start}, len={})",
                bytes.len()
            )));
        }

        let entries = parse_directory_tree(&bytes[header_size..data_section_start])?;
        Ok(Self {
            dir_vpk_path: None,
            in_memory_bytes: Some(bytes),
            version,
            data_section_start: data_section_start as u64,
            entries,
        })
    }

    /// Returns the parsed VPK format version (`1` or `2`).
    #[inline]
    pub fn version(&self) -> u32 {
        self.version
    }

    /// Returns the byte offset where the inline file data section begins.
    #[inline]
    pub fn data_section_start(&self) -> u64 {
        self.data_section_start
    }

    /// Returns the number of entries in the archive directory.
    #[inline]
    pub fn len(&self) -> usize {
        self.entries.len()
    }

    /// Returns true if the archive contains no entries.
    #[inline]
    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    /// Checks whether a normalized relative path exists (case-insensitive).
    pub fn contains(&self, relative_path: &str) -> bool {
        let key = normalize_vpk_path(relative_path);
        self.entries.contains_key(&key)
    }

    /// Returns metadata for a normalized relative path (case-insensitive).
    pub fn get_entry_info(&self, relative_path: &str) -> Option<&VpkEntryInfo> {
        let key = normalize_vpk_path(relative_path);
        self.entries.get(&key)
    }

    /// Lists all normalized relative file paths in deterministic case-insensitive order.
    pub fn list_entries(&self) -> Vec<String> {
        let mut keys: Vec<String> = self.entries.keys().cloned().collect();
        keys.sort_by(|a, b| a.to_ascii_lowercase().cmp(&b.to_ascii_lowercase()));
        keys
    }

    /// Lists all normalized paths starting with `prefix` (case-insensitive, `/` normalized).
    pub fn list_entries_with_prefix(&self, prefix: &str) -> Vec<String> {
        let norm_prefix = normalize_vpk_path(prefix);
        let mut keys: Vec<String> = self
            .entries
            .keys()
            .filter(|k| k.starts_with(&norm_prefix))
            .cloned()
            .collect();
        keys.sort();
        keys
    }

    /// Lists all normalized paths ending with `.ext` (case-insensitive; leading dot optional).
    pub fn list_entries_with_extension(&self, ext: &str) -> Vec<String> {
        let clean = ext.trim().trim_start_matches('.').to_ascii_lowercase();
        if clean.is_empty() {
            return Vec::new();
        }
        let suffix = format!(".{clean}");
        let mut keys: Vec<String> = self
            .entries
            .keys()
            .filter(|k| k.ends_with(&suffix))
            .cloned()
            .collect();
        keys.sort();
        keys
    }

    /// Extracts the complete file payload (preload bytes + inline or numbered chunk bytes) for
    /// `relative_path` with strict bounds and overflow validation.
    pub fn read_entry(&self, relative_path: &str) -> Result<Vec<u8>, SourceEngineError> {
        let key = normalize_vpk_path(relative_path);
        let entry = self
            .entries
            .get(&key)
            .ok_or_else(|| SourceEngineError::NotFound(format!("VPK entry '{key}' not found")))?;

        let entry_len = entry.entry_length as usize;
        let total_len = entry
            .preload_bytes
            .len()
            .checked_add(entry_len)
            .ok_or_else(|| {
                SourceEngineError::BoundsOverflow("VPK entry total size overflow".to_owned())
            })?;
        if total_len > MAX_SINGLE_ENTRY_BYTES {
            return Err(SourceEngineError::BoundsOverflow(format!(
                "VPK entry '{key}' size {total_len} exceeds safety cap"
            )));
        }

        if entry_len == 0 {
            return Ok(entry.preload_bytes.clone());
        }

        if let Some(mem) = &self.in_memory_bytes {
            if entry.archive_index != INLINE_ARCHIVE_INDEX {
                return Err(SourceEngineError::NotFound(format!(
                    "In-memory VPK cannot resolve external archive chunk {}",
                    entry.archive_index
                )));
            }
            let start = usize::try_from(
                self.data_section_start
                    .checked_add(entry.entry_offset as u64)
                    .ok_or_else(|| {
                        SourceEngineError::BoundsOverflow("VPK inline offset overflow".to_owned())
                    })?,
            )
            .map_err(|_| {
                SourceEngineError::BoundsOverflow("VPK inline offset exceeds usize".to_owned())
            })?;
            let end = start.checked_add(entry_len).ok_or_else(|| {
                SourceEngineError::BoundsOverflow("VPK inline end offset overflow".to_owned())
            })?;
            if end > mem.len() {
                return Err(SourceEngineError::BoundsOverflow(format!(
                    "VPK entry '{key}' out of bounds (start={start}, len={entry_len}, buf={})",
                    mem.len()
                )));
            }

            let mut out = Vec::with_capacity(total_len);
            out.extend_from_slice(&entry.preload_bytes);
            out.extend_from_slice(&mem[start..end]);
            return Ok(out);
        }

        let dir_path = self.dir_vpk_path.as_ref().ok_or_else(|| {
            SourceEngineError::InvalidData("VpkArchive has neither path nor buffer".to_owned())
        })?;

        let (source_path, offset): (PathBuf, u64) = if entry.archive_index == INLINE_ARCHIVE_INDEX {
            let off = self
                .data_section_start
                .checked_add(entry.entry_offset as u64)
                .ok_or_else(|| {
                    SourceEngineError::BoundsOverflow("VPK inline offset overflow".to_owned())
                })?;
            (dir_path.clone(), off)
        } else {
            let chunk_path = resolve_numbered_chunk_path(dir_path, entry.archive_index)?;
            (chunk_path, entry.entry_offset as u64)
        };

        if !source_path.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "VPK archive chunk '{}' not found",
                source_path.display()
            )));
        }

        let mut file = File::open(&source_path)?;
        let file_len = file.metadata()?.len();
        let end = offset.checked_add(entry_len as u64).ok_or_else(|| {
            SourceEngineError::BoundsOverflow("VPK chunk read end overflow".to_owned())
        })?;
        if end > file_len {
            return Err(SourceEngineError::BoundsOverflow(format!(
                "VPK entry '{key}' exceeds archive '{}' (offset={offset}, len={entry_len}, file_len={file_len})",
                source_path.display()
            )));
        }

        let mut out = vec![0u8; total_len];
        let preload_len = entry.preload_bytes.len();
        if preload_len > 0 {
            out[..preload_len].copy_from_slice(&entry.preload_bytes);
        }

        file.seek(SeekFrom::Start(offset))?;
        file.read_exact(&mut out[preload_len..])?;
        Ok(out)
    }
}

/// Global cache & high-level static facade mirroring C# `SourceVpkReader`.
pub struct SourceVpkReader;

static INDEX_CACHE: Lazy<RwLock<HashMap<String, Option<Arc<VpkArchive>>>>> =
    Lazy::new(|| RwLock::new(HashMap::new()));

impl SourceVpkReader {
    /// Attempts to read a game-relative asset (e.g. `"models/v_models/v_rifle.mdl"`) from
    /// loose files or official L4D2 VPK archives (`update/pak01_dir.vpk` -> DLC3..1 -> `left4dead2`).
    pub fn try_read_asset(
        l4d2_root_or_models_dir: Option<&Path>,
        relative_path: &str,
    ) -> Option<Vec<u8>> {
        let root = l4d2_root_or_models_dir?;
        if root.as_os_str().is_empty() || relative_path.trim().is_empty() {
            return None;
        }

        let normalized_rel = relative_path.replace('\\', "/");
        let normalized_rel = normalized_rel.trim_start_matches('/');
        if normalized_rel.is_empty() {
            return None;
        }

        // 1. Check direct loose files first
        let mut loose_candidates: Vec<PathBuf> = vec![
            root.join(normalized_rel),
            root.join("official").join(normalized_rel),
            root.join("update").join(normalized_rel),
            root.join("left4dead2_dlc3").join(normalized_rel),
            root.join("left4dead2_dlc2").join(normalized_rel),
            root.join("left4dead2_dlc1").join(normalized_rel),
            root.join("left4dead2").join(normalized_rel),
        ];
        if normalized_rel.len() > 7 && normalized_rel[..7].eq_ignore_ascii_case("models/") {
            loose_candidates.push(root.join(&normalized_rel[7..]));
        }

        for candidate in loose_candidates {
            if candidate.is_file() {
                if let Ok(bytes) = fs::read(&candidate) {
                    return Some(bytes);
                }
            }
        }

        // 2. Check VPK directories (update & DLCs override base left4dead2)
        let vpk_candidates = [
            root.join("update").join("pak01_dir.vpk"),
            root.join("left4dead2_dlc3").join("pak01_dir.vpk"),
            root.join("left4dead2_dlc2").join("pak01_dir.vpk"),
            root.join("left4dead2_dlc1").join("pak01_dir.vpk"),
            root.join("left4dead2").join("pak01_dir.vpk"),
            root.join("pak01_dir.vpk"),
            root.join("update_pak01_dir.vpk"),
            root.join("left4dead2_dlc3_pak01_dir.vpk"),
            root.join("left4dead2_dlc2_pak01_dir.vpk"),
            root.join("left4dead2_dlc1_pak01_dir.vpk"),
            root.join("left4dead2_pak01_dir.vpk"),
        ];

        for vpk_path in &vpk_candidates {
            if !vpk_path.is_file() {
                continue;
            }
            if let Some(bytes) = Self::try_read_from_vpk(vpk_path, normalized_rel) {
                return Some(bytes);
            }
        }

        None
    }

    /// Lists all normalized relative file paths stored in a VPK archive.
    pub fn list_entries(dir_vpk_path: &Path) -> Vec<String> {
        match Self::get_or_load_index(dir_vpk_path) {
            Some(archive) => archive.list_entries(),
            None => Vec::new(),
        }
    }

    /// Lists all normalized paths inside `dir_vpk_path` starting with `prefix` (case-insensitive).
    pub fn list_entries_with_prefix(dir_vpk_path: &Path, prefix: &str) -> Vec<String> {
        match Self::get_or_load_index(dir_vpk_path) {
            Some(archive) => archive.list_entries_with_prefix(prefix),
            None => Vec::new(),
        }
    }

    /// Lists all normalized paths inside `dir_vpk_path` with extension `ext` (case-insensitive).
    pub fn list_entries_with_extension(dir_vpk_path: &Path, ext: &str) -> Vec<String> {
        match Self::get_or_load_index(dir_vpk_path) {
            Some(archive) => archive.list_entries_with_extension(ext),
            None => Vec::new(),
        }
    }

    /// Invalidates any cached VPK directory index for `dir_vpk_path` (e.g. after overwriting a temp VPK).
    pub fn invalidate_cache(dir_vpk_path: &Path) {
        let key = cache_key(dir_vpk_path);
        if key.is_empty() {
            return;
        }
        if let Ok(mut guard) = INDEX_CACHE.write() {
            guard.remove(&key);
        }
    }

    /// Reads an entry from `dir_vpk_path` with typed error reporting.
    pub fn read_from_vpk(
        dir_vpk_path: &Path,
        relative_path: &str,
    ) -> Result<Vec<u8>, SourceEngineError> {
        if !dir_vpk_path.is_file() {
            return Err(SourceEngineError::NotFound(format!(
                "VPK file '{}' not found",
                dir_vpk_path.display()
            )));
        }
        let archive = match Self::get_or_load_index(dir_vpk_path) {
            Some(arc) => arc,
            None => {
                // Re-attempt open to surface the exact parse error
                return VpkArchive::open(dir_vpk_path)?.read_entry(relative_path);
            }
        };
        archive.read_entry(relative_path)
    }

    /// Attempts to read an entry from `dir_vpk_path`, returning `None` on missing or invalid data.
    pub fn try_read_from_vpk(dir_vpk_path: &Path, relative_path: &str) -> Option<Vec<u8>> {
        Self::read_from_vpk(dir_vpk_path, relative_path).ok()
    }

    fn get_or_load_index(dir_vpk_path: &Path) -> Option<Arc<VpkArchive>> {
        if !dir_vpk_path.is_file() {
            return None;
        }
        let key = cache_key(dir_vpk_path);
        if let Ok(guard) = INDEX_CACHE.read() {
            if let Some(cached) = guard.get(&key) {
                return cached.clone();
            }
        }

        let loaded = VpkArchive::open(dir_vpk_path).ok().map(Arc::new);
        if let Ok(mut guard) = INDEX_CACHE.write() {
            guard.insert(key, loaded.clone());
        }
        loaded
    }
}

/// Normalizes a VPK virtual path to lowercase forward-slash form with no leading slash.
pub fn normalize_vpk_path(raw: &str) -> String {
    raw.replace('\\', "/")
        .trim_start_matches('/')
        .to_ascii_lowercase()
}

fn cache_key(path: &Path) -> String {
    path.to_string_lossy().to_ascii_lowercase()
}

/// Replaces `_dir.vpk` suffix (case-insensitive) with `_{archive_index:03}.vpk`.
fn resolve_numbered_chunk_path(
    dir_vpk_path: &Path,
    archive_index: u16,
) -> Result<PathBuf, SourceEngineError> {
    let raw = dir_vpk_path.to_string_lossy();
    let lower = raw.to_ascii_lowercase();
    let replacement = format!("_{archive_index:03}.vpk");
    if let Some(pos) = lower.rfind("_dir.vpk") {
        let mut out = String::with_capacity(raw.len());
        out.push_str(&raw[..pos]);
        out.push_str(&replacement);
        out.push_str(&raw[pos + "_dir.vpk".len()..]);
        Ok(PathBuf::from(out))
    } else if let Some(pos) = lower.rfind(".vpk") {
        let mut out = String::with_capacity(raw.len() + 4);
        out.push_str(&raw[..pos]);
        out.push_str(&replacement);
        Ok(PathBuf::from(out))
    } else {
        Err(SourceEngineError::InvalidData(format!(
            "Cannot derive numbered VPK chunk {archive_index:03} from '{}'",
            dir_vpk_path.display()
        )))
    }
}

fn parse_directory_tree(tree: &[u8]) -> Result<HashMap<String, VpkEntryInfo>, SourceEngineError> {
    let mut entries = HashMap::with_capacity(256);
    let mut pos = 0usize;

    while pos < tree.len() {
        let ext = read_cstring(tree, &mut pos)?;
        if ext.is_empty() {
            break;
        }

        while pos < tree.len() {
            let dir = read_cstring(tree, &mut pos)?;
            if dir.is_empty() {
                break;
            }

            while pos < tree.len() {
                let name = read_cstring(tree, &mut pos)?;
                if name.is_empty() {
                    break;
                }

                let meta_end = pos.checked_add(18).ok_or_else(|| {
                    SourceEngineError::BoundsOverflow("VPK entry header overflow".to_owned())
                })?;
                if meta_end > tree.len() {
                    return Err(SourceEngineError::InvalidData(
                        "Truncated VPK directory entry header".to_owned(),
                    ));
                }

                let crc = u32::from_le_bytes([
                    tree[pos],
                    tree[pos + 1],
                    tree[pos + 2],
                    tree[pos + 3],
                ]);
                let preload_len = u16::from_le_bytes([tree[pos + 4], tree[pos + 5]]) as usize;
                let archive_index = u16::from_le_bytes([tree[pos + 6], tree[pos + 7]]);
                let entry_offset = u32::from_le_bytes([
                    tree[pos + 8],
                    tree[pos + 9],
                    tree[pos + 10],
                    tree[pos + 11],
                ]);
                let entry_length = u32::from_le_bytes([
                    tree[pos + 12],
                    tree[pos + 13],
                    tree[pos + 14],
                    tree[pos + 15],
                ]);
                let terminator = u16::from_le_bytes([tree[pos + 16], tree[pos + 17]]);
                pos = meta_end;

                if terminator != ENTRY_TERMINATOR {
                    return Err(SourceEngineError::InvalidData(format!(
                        "Invalid VPK entry terminator 0x{terminator:04X} (expected 0xFFFF)"
                    )));
                }

                let preload_end = pos.checked_add(preload_len).ok_or_else(|| {
                    SourceEngineError::BoundsOverflow("VPK preload length overflow".to_owned())
                })?;
                if preload_end > tree.len() {
                    return Err(SourceEngineError::InvalidData(
                        "Truncated VPK preload bytes inside directory tree".to_owned(),
                    ));
                }
                let preload_bytes = if preload_len > 0 {
                    tree[pos..preload_end].to_vec()
                } else {
                    Vec::new()
                };
                pos = preload_end;

                let file_part = if ext == " " {
                    name
                } else {
                    format!("{name}.{ext}")
                };
                let full_key = if dir == " " {
                    file_part.to_ascii_lowercase()
                } else {
                    format!("{dir}/{file_part}")
                        .replace('\\', "/")
                        .trim_start_matches('/')
                        .to_ascii_lowercase()
                };

                entries.insert(
                    full_key,
                    VpkEntryInfo {
                        crc,
                        archive_index,
                        entry_offset,
                        entry_length,
                        preload_bytes,
                    },
                );
            }
        }
    }

    Ok(entries)
}

fn read_cstring(buf: &[u8], pos: &mut usize) -> Result<String, SourceEngineError> {
    let start = *pos;
    if start >= buf.len() {
        return Ok(String::new());
    }
    let Some(rel_nul) = buf[start..].iter().position(|&b| b == 0) else {
        return Err(SourceEngineError::InvalidData(
            "Unterminated C-string in VPK directory tree".to_owned(),
        ));
    };
    let slice = &buf[start..start + rel_nul];
    *pos = start + rel_nul + 1;
    Ok(String::from_utf8_lossy(slice).into_owned())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::formats::{VpkFileEntry, VpkWriter};

    fn unique_temp_dir(tag: &str) -> PathBuf {
        let mut p = std::env::temp_dir();
        let pid = std::process::id();
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        p.push(format!("manikin_vpk_reader_{tag}_{pid}_{nanos}"));
        fs::create_dir_all(&p).unwrap();
        p
    }

    #[test]
    fn roundtrip_with_vpk_writer_inline_and_disk() {
        let entries = vec![
            VpkFileEntry::new("addoninfo.txt", b"AddonInfo { addonTitle \"Test\" }".to_vec()),
            VpkFileEntry::new(
                "models/survivors/survivor_teenangst.mdl",
                vec![0x49, 0x44, 0x53, 0x54, 1, 2, 3, 4],
            ),
            VpkFileEntry::new(
                "materials/models/test/body.vmt",
                b"VertexLitGeneric { \"$basetexture\" \"models/test/body\" }".to_vec(),
            ),
        ];

        let dir = unique_temp_dir("rt");
        let vpk_path = dir.join("test_addon.vpk");
        VpkWriter::write(&entries, &vpk_path).expect("VpkWriter must succeed");

        // Disk-backed reading via SourceVpkReader (case-insensitive & backslash tolerant)
        let listed = SourceVpkReader::list_entries(&vpk_path);
        assert_eq!(listed.len(), 3);
        assert_eq!(
            SourceVpkReader::list_entries_with_prefix(&vpk_path, "MODELS\\SURVIVORS/"),
            vec!["models/survivors/survivor_teenangst.mdl".to_owned()]
        );
        assert_eq!(
            SourceVpkReader::list_entries_with_extension(&vpk_path, ".VMT"),
            vec!["materials/models/test/body.vmt".to_owned()]
        );

        let mdl_bytes = SourceVpkReader::read_from_vpk(
            &vpk_path,
            "\\MODELS\\SURVIVORS\\SURVIVOR_TEENANGST.MDL",
        )
        .unwrap();
        assert_eq!(mdl_bytes, vec![0x49, 0x44, 0x53, 0x54, 1, 2, 3, 4]);

        // In-memory parsing round-trip
        let raw_vpk = fs::read(&vpk_path).unwrap();
        let mem_arc = VpkArchive::from_bytes(raw_vpk).unwrap();
        assert_eq!(mem_arc.version(), 1);
        assert!(mem_arc.contains("ADDONINFO.TXT"));
        assert_eq!(
            mem_arc.read_entry("addoninfo.txt").unwrap(),
            b"AddonInfo { addonTitle \"Test\" }"
        );

        SourceVpkReader::invalidate_cache(&vpk_path);
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn reads_vpk_v2_multipart_numbered_chunk_with_preload() {
        let dir = unique_temp_dir("v2_multi");
        let dir_vpk = dir.join("pak01_dir.vpk");
        let chunk_000 = dir.join("pak01_000.vpk");

        // Chunk 000 payload: 10 bytes padding + "WORLD!"
        let mut chunk_data = vec![0u8; 10];
        chunk_data.extend_from_slice(b"WORLD!");
        fs::write(&chunk_000, &chunk_data).unwrap();

        // Build directory tree for "models/test.txt" with preload "HELLO " + chunk 0 offset 10 len 6
        let mut tree = Vec::new();
        tree.extend_from_slice(b"txt\0");
        tree.extend_from_slice(b"models\0");
        tree.extend_from_slice(b"test\0");
        tree.extend_from_slice(&0u32.to_le_bytes()); // crc
        tree.extend_from_slice(&6u16.to_le_bytes()); // preload_bytes
        tree.extend_from_slice(&0u16.to_le_bytes()); // archive_index = 000
        tree.extend_from_slice(&10u32.to_le_bytes()); // entry_offset
        tree.extend_from_slice(&6u32.to_le_bytes()); // entry_length
        tree.extend_from_slice(&0xFFFFu16.to_le_bytes()); // terminator
        tree.extend_from_slice(b"HELLO "); // preload payload
        tree.extend_from_slice(&[0u8, 0u8, 0u8]); // end name, end dir, end ext

        // VPK v2 28-byte header
        let mut vpk2 = Vec::new();
        vpk2.extend_from_slice(&VPK_SIGNATURE.to_le_bytes());
        vpk2.extend_from_slice(&2u32.to_le_bytes());
        vpk2.extend_from_slice(&(tree.len() as u32).to_le_bytes());
        vpk2.extend_from_slice(&[0u8; 16]); // 4 extra v2 header u32 fields
        vpk2.extend_from_slice(&tree);
        fs::write(&dir_vpk, &vpk2).unwrap();

        let arc = VpkArchive::open(&dir_vpk).unwrap();
        assert_eq!(arc.version(), 2);
        let data = arc.read_entry("models/test.txt").unwrap();
        assert_eq!(data, b"HELLO WORLD!");

        // Also test try_read_asset discovering pak01_dir.vpk directly inside root
        let via_asset = SourceVpkReader::try_read_asset(Some(&dir), "models/test.txt").unwrap();
        assert_eq!(via_asset, b"HELLO WORLD!");

        SourceVpkReader::invalidate_cache(&dir_vpk);
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn rejects_malformed_and_truncated_vpk_safely() {
        // Too small
        assert!(VpkArchive::from_bytes(vec![1, 2, 3]).is_err());

        // Bad signature
        assert!(VpkArchive::from_bytes(vec![0u8; 32]).is_err());

        // Unsupported version 99
        let mut bad_ver = Vec::new();
        bad_ver.extend_from_slice(&VPK_SIGNATURE.to_le_bytes());
        bad_ver.extend_from_slice(&99u32.to_le_bytes());
        bad_ver.extend_from_slice(&0u32.to_le_bytes());
        assert!(matches!(
            VpkArchive::from_bytes(bad_ver),
            Err(SourceEngineError::UnsupportedVersion(_))
        ));

        // Tree size overflows buffer
        let mut bad_tree = Vec::new();
        bad_tree.extend_from_slice(&VPK_SIGNATURE.to_le_bytes());
        bad_tree.extend_from_slice(&1u32.to_le_bytes());
        bad_tree.extend_from_slice(&99999u32.to_le_bytes());
        assert!(matches!(
            VpkArchive::from_bytes(bad_tree),
            Err(SourceEngineError::BoundsOverflow(_))
        ));

        // Entry offset/length overflows buffer (no panic / no OOM)
        let mut tree = Vec::new();
        tree.extend_from_slice(b"bin\0 \0evil\0");
        tree.extend_from_slice(&0u32.to_le_bytes());
        tree.extend_from_slice(&0u16.to_le_bytes());
        tree.extend_from_slice(&INLINE_ARCHIVE_INDEX.to_le_bytes());
        tree.extend_from_slice(&0xFFFF_FFFFu32.to_le_bytes());
        tree.extend_from_slice(&0xFFFF_FFFFu32.to_le_bytes());
        tree.extend_from_slice(&0xFFFFu16.to_le_bytes());
        tree.extend_from_slice(&[0u8, 0u8, 0u8]);

        let mut evil = Vec::new();
        evil.extend_from_slice(&VPK_SIGNATURE.to_le_bytes());
        evil.extend_from_slice(&1u32.to_le_bytes());
        evil.extend_from_slice(&(tree.len() as u32).to_le_bytes());
        evil.extend_from_slice(&tree);

        let arc = VpkArchive::from_bytes(evil).unwrap();
        assert!(matches!(
            arc.read_entry("evil.bin"),
            Err(SourceEngineError::BoundsOverflow(_))
        ));
    }
}
