//! Pure Rust Valve VPK v1 single-archive packer (Signature `0x55AA1234`, Version 1).
//!
//! Output archives match Left 4 Dead 2's official `bin\vpk.exe` format, including IEEE CRC32,
//! canonical extension -> directory -> file tree ordering, junk-file filtering, and `<= 60`-byte
//! UTF-8 safe outer `.vpk` filename truncation protection.

use byteorder::{LittleEndian, WriteBytesExt};
use std::collections::{BTreeMap, HashSet};
use std::fs::{self, File};
use std::io::{self, BufWriter, Write};
use std::path::{Path, PathBuf};

/// Valve VPK binary signature (`0x55AA1234`).
pub const VPK_SIGNATURE: u32 = 0x55AA_1234;
/// Valve VPK format version 1 (used by Left 4 Dead 2).
pub const VPK_VERSION_1: u32 = 1;
/// Archive index indicating file payload is embedded inside this single `.vpk`.
const EMBEDDED_ARCHIVE_INDEX: u16 = 0x7FFF;
/// Entry terminator marking end of a single directory entry record.
const ENTRY_TERMINATOR: u16 = 0xFFFF;

/// Maximum UTF-8 byte length for outer L4D2 `.vpk` filenames (including `.vpk`)
/// to prevent Source Engine filesystem path/mount truncation on non-ASCII names.
pub const MAX_VPK_FILENAME_UTF8_BYTES: usize = 60;

/// Single file entry to pack into a VPK v1 archive.
#[derive(Debug, Clone)]
pub struct VpkFileEntry {
    pub relative_path: String,
    pub data: Vec<u8>,
}

impl VpkFileEntry {
    pub fn new(relative_path: impl Into<String>, data: impl Into<Vec<u8>>) -> Self {
        Self {
            relative_path: relative_path.into(),
            data: data.into(),
        }
    }
}

pub struct VpkWriter;

impl VpkWriter {
    /// Computes standard IEEE 802.3 CRC32 (polynomial `0xEDB88320`), matching Valve `vpk.exe`.
    #[inline]
    pub fn compute_crc32(data: &[u8]) -> u32 {
        crc32fast::hash(data)
    }

    /// Truncates a string to at most `max_utf8_bytes` on a valid UTF-8 scalar boundary.
    pub fn truncate_utf8_safe(text: &str, max_utf8_bytes: usize) -> &str {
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

    /// Sanitizes and truncates an outer `.vpk` filename (basename only) so its UTF-8 byte length
    /// including the `.vpk` suffix never exceeds `MAX_VPK_FILENAME_UTF8_BYTES` (60 bytes) and
    /// never splits a multi-byte UTF-8 character.
    pub fn sanitize_vpk_filename(raw_name: &str) -> String {
        Self::sanitize_vpk_filename_with_limit(raw_name, MAX_VPK_FILENAME_UTF8_BYTES)
    }

    /// Sanitizes and truncates an outer `.vpk` filename to `<= max_utf8_bytes` (minimum 5 bytes).
    pub fn sanitize_vpk_filename_with_limit(raw_name: &str, max_utf8_bytes: usize) -> String {
        let limit = max_utf8_bytes.max(5);
        let suffix = ".vpk";

        // Strip trailing .vpk (case-insensitive) before sanitizing the stem
        let trimmed = raw_name.trim();
        let stem_raw = if trimmed.len() >= 4 && trimmed[trimmed.len() - 4..].eq_ignore_ascii_case(suffix) {
            &trimmed[..trimmed.len() - 4]
        } else {
            trimmed
        };

        let mut cleaned = String::with_capacity(stem_raw.len());
        let mut prev_space = false;
        for ch in stem_raw.chars() {
            if ch.is_control()
                || matches!(ch, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*')
            {
                continue;
            }
            if ch.is_whitespace() {
                if !prev_space && !cleaned.is_empty() {
                    cleaned.push(' ');
                    prev_space = true;
                }
                continue;
            }
            cleaned.push(ch);
            prev_space = false;
        }

        let cleaned = cleaned.trim_matches(|c: char| c.is_whitespace() || c == '.');
        let stem = if cleaned.is_empty() { "addon" } else { cleaned };
        let max_stem_bytes = limit - suffix.len();
        let truncated = Self::truncate_utf8_safe(stem, max_stem_bytes)
            .trim_end_matches(|c: char| c.is_whitespace() || c == '.');
        let final_stem = if truncated.is_empty() { "a" } else { truncated };
        format!("{final_stem}{suffix}")
    }

    /// Applies `<= 60`-byte UTF-8 safe filename protection to the filename component of `path`,
    /// preserving any parent directory.
    pub fn ensure_safe_vpk_path(path: &Path) -> PathBuf {
        let raw_name = path
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("addon.vpk");
        let safe_name = Self::sanitize_vpk_filename(raw_name);
        match path.parent() {
            Some(parent) if !parent.as_os_str().is_empty() => parent.join(safe_name),
            _ => PathBuf::from(safe_name),
        }
    }

    /// Packs all non-junk files recursively under `source_directory` into a single `.vpk` file.
    pub fn write_from_directory(source_directory: &Path, output_vpk_path: &Path) -> io::Result<()> {
        if !source_directory.is_dir() {
            return Err(io::Error::new(
                io::ErrorKind::NotFound,
                format!(
                    "VPK source directory not found: {}",
                    source_directory.display()
                ),
            ));
        }

        let mut entries = Vec::new();
        collect_dir_files(source_directory, source_directory, &mut entries)?;
        Self::write(&entries, output_vpk_path)
    }

    /// Writes `files` into a VPK v1 archive at `output_vpk_path`.
    pub fn write(files: &[VpkFileEntry], output_vpk_path: &Path) -> io::Result<()> {
        if let Some(parent) = output_vpk_path.parent() {
            if !parent.as_os_str().is_empty() {
                fs::create_dir_all(parent)?;
            }
        }
        let file = File::create(output_vpk_path)?;
        let mut writer = BufWriter::new(file);
        Self::write_to_writer(files, &mut writer)?;
        writer.flush()
    }

    /// Writes `files` into a VPK v1 archive using `ensure_safe_vpk_path(output_vpk_path)`
    /// (`<= 60` UTF-8 bytes filename protection) and returns the actual written path.
    pub fn write_safe(files: &[VpkFileEntry], output_vpk_path: &Path) -> io::Result<PathBuf> {
        let safe_path = Self::ensure_safe_vpk_path(output_vpk_path);
        Self::write(files, &safe_path)?;
        Ok(safe_path)
    }

    /// Serializes `files` into an in-memory VPK v1 archive byte vector.
    pub fn write_to_vec(files: &[VpkFileEntry]) -> io::Result<Vec<u8>> {
        let mut out = Vec::new();
        Self::write_to_writer(files, &mut out)?;
        Ok(out)
    }

    /// Writes a Valve VPK v1 archive stream from `files`.
    pub fn write_to_writer<W: Write>(files: &[VpkFileEntry], output: &mut W) -> io::Result<()> {
        // Sort deterministically by normalized relative path (case-insensitive, preserving input order on ties)
        let normalized_paths: Vec<String> = files
            .iter()
            .map(|f| f.relative_path.replace('\\', "/").trim_start_matches('/').to_owned())
            .collect();
        let mut sorted_indices: Vec<usize> = (0..files.len()).collect();
        sorted_indices.sort_by(|&a, &b| {
            cmp_ordinal_ignore_case(&normalized_paths[a], &normalized_paths[b])
        });

        // Organize as: Extension -> Directory -> Vec<(FileNameWithoutExt, DataSlice, Crc32, DataOffset)>
        type EntryTuple<'a> = (String, &'a [u8], u32, u32);
        let mut tree: BTreeMap<String, BTreeMap<String, Vec<EntryTuple<'_>>>> = BTreeMap::new();

        let mut running_offset = 0u32;
        let mut ordered_data_chunks: Vec<&[u8]> = Vec::with_capacity(files.len());
        let mut seen_normalized_paths: HashSet<String> = HashSet::with_capacity(files.len());

        for idx in sorted_indices {
            let f = &files[idx];
            let norm = f.relative_path.replace('\\', "/");
            let norm = norm.trim_start_matches('/');
            if norm.trim().is_empty() || should_skip_archive_path(norm) {
                continue;
            }
            let dedup_key = norm.to_lowercase();
            if !seen_normalized_paths.insert(dedup_key) {
                continue;
            }

            let (dir, leaf) = match norm.rfind('/') {
                Some(last_slash) => (norm[..last_slash].to_lowercase(), &norm[last_slash + 1..]),
                None => (" ".to_owned(), norm),
            };

            let (ext, name) = match leaf.rfind('.') {
                Some(dot) if dot > 0 && dot + 1 < leaf.len() => (
                    leaf[dot + 1..].to_lowercase(),
                    leaf[..dot].to_lowercase(),
                ),
                _ => (" ".to_owned(), leaf.to_lowercase()),
            };

            let data = f.data.as_slice();
            let crc = Self::compute_crc32(data);
            tree.entry(ext)
                .or_default()
                .entry(dir)
                .or_default()
                .push((name, data, crc, running_offset));
            ordered_data_chunks.push(data);
            running_offset = running_offset
                .checked_add(data.len() as u32)
                .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "VPK payload exceeds 4 GiB"))?;
        }

        // Build directory tree into memory to measure exact TreeSize
        let mut tree_bytes = Vec::new();
        for (ext, dir_map) in &tree {
            write_cstring(&mut tree_bytes, ext)?;
            for (dir, file_list) in dir_map {
                write_cstring(&mut tree_bytes, dir)?;
                for (name, data, crc, offset) in file_list {
                    write_cstring(&mut tree_bytes, name)?;
                    tree_bytes.write_u32::<LittleEndian>(*crc)?;
                    tree_bytes.write_u16::<LittleEndian>(0)?; // preload bytes
                    tree_bytes.write_u16::<LittleEndian>(EMBEDDED_ARCHIVE_INDEX)?;
                    tree_bytes.write_u32::<LittleEndian>(*offset)?;
                    tree_bytes.write_u32::<LittleEndian>(data.len() as u32)?;
                    tree_bytes.write_u16::<LittleEndian>(ENTRY_TERMINATOR)?;
                }
                tree_bytes.write_u8(0)?; // end of files in dir
            }
            tree_bytes.write_u8(0)?; // end of dirs in ext
        }
        tree_bytes.write_u8(0)?; // end of tree

        // 12-byte VPK v1 header
        output.write_u32::<LittleEndian>(VPK_SIGNATURE)?;
        output.write_u32::<LittleEndian>(VPK_VERSION_1)?;
        output.write_u32::<LittleEndian>(tree_bytes.len() as u32)?;

        // Directory tree
        output.write_all(&tree_bytes)?;

        // Concatenated payload bytes
        for chunk in ordered_data_chunks {
            output.write_all(chunk)?;
        }
        Ok(())
    }
}

fn collect_dir_files(root: &Path, current: &Path, out: &mut Vec<VpkFileEntry>) -> io::Result<()> {
    let mut dir_entries: Vec<_> = fs::read_dir(current)?.collect::<Result<Vec<_>, _>>()?;
    dir_entries.sort_by_key(|e| e.file_name());
    for entry in dir_entries {
        let path = entry.path();
        if path.is_dir() {
            collect_dir_files(root, &path, out)?;
        } else if path.is_file() {
            let rel = path
                .strip_prefix(root)
                .map_err(|e| io::Error::new(io::ErrorKind::Other, e))?
                .to_string_lossy()
                .replace('\\', "/");
            if should_skip_archive_path(&rel) {
                continue;
            }
            let data = fs::read(&path)?;
            out.push(VpkFileEntry::new(rel, data));
        }
    }
    Ok(())
}

fn should_skip_archive_path(normalized_path: &str) -> bool {
    if normalized_path.trim().is_empty() {
        return true;
    }
    for segment in normalized_path.split('/') {
        if segment.is_empty() {
            continue;
        }
        if segment.starts_with('.') {
            return true;
        }
        if segment.eq_ignore_ascii_case("__MACOSX")
            || segment.eq_ignore_ascii_case("Thumbs.db")
            || segment.eq_ignore_ascii_case(".DS_Store")
            || segment.eq_ignore_ascii_case("desktop.ini")
        {
            return true;
        }
    }
    false
}

fn write_cstring<W: Write>(w: &mut W, s: &str) -> io::Result<()> {
    w.write_all(s.as_bytes())?;
    w.write_u8(0)
}

fn cmp_ordinal_ignore_case(a: &str, b: &str) -> std::cmp::Ordering {
    for (ca, cb) in a.chars().zip(b.chars()) {
        let la = ca.to_ascii_lowercase();
        let lb = cb.to_ascii_lowercase();
        if la != lb {
            return la.cmp(&lb);
        }
    }
    a.len().cmp(&b.len())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn read_cstr(data: &[u8], cursor: &mut usize) -> String {
        let start = *cursor;
        while data[*cursor] != 0 {
            *cursor += 1;
        }
        let s = std::str::from_utf8(&data[start..*cursor])
            .expect("valid UTF-8")
            .to_owned();
        *cursor += 1;
        s
    }

    #[test]
    fn vpk_v1_header_tree_crc32_and_payload_verify() {
        let entries = vec![
            VpkFileEntry::new("addoninfo.txt", b"\"AddonInfo\" {}".to_vec()),
            VpkFileEntry::new("materials\\models\\test\\body.vmt", b"\"VertexLitGeneric\" {}".to_vec()),
            VpkFileEntry::new(".DS_Store", b"ignored".to_vec()),
            VpkFileEntry::new("__MACOSX/foo.txt", b"ignored".to_vec()),
            VpkFileEntry::new("MATERIALS/MODELS/TEST/BODY.VMT", b"duplicate".to_vec()),
        ];

        let vpk = VpkWriter::write_to_vec(&entries).expect("pack vpk");
        assert!(vpk.len() > 12);

        let sig = u32::from_le_bytes(vpk[0..4].try_into().unwrap());
        let ver = u32::from_le_bytes(vpk[4..8].try_into().unwrap());
        let tree_size = u32::from_le_bytes(vpk[8..12].try_into().unwrap()) as usize;
        assert_eq!(sig, VPK_SIGNATURE);
        assert_eq!(ver, VPK_VERSION_1);

        let data_base = 12 + tree_size;
        let mut cur = 12usize;
        let mut unpacked = BTreeMap::new();
        loop {
            let ext = read_cstr(&vpk, &mut cur);
            if ext.is_empty() {
                break;
            }
            loop {
                let dir = read_cstr(&vpk, &mut cur);
                if dir.is_empty() {
                    break;
                }
                loop {
                    let name = read_cstr(&vpk, &mut cur);
                    if name.is_empty() {
                        break;
                    }
                    let crc = u32::from_le_bytes(vpk[cur..cur + 4].try_into().unwrap());
                    let preload = u16::from_le_bytes(vpk[cur + 4..cur + 6].try_into().unwrap());
                    let archive_idx = u16::from_le_bytes(vpk[cur + 6..cur + 8].try_into().unwrap());
                    let offset = u32::from_le_bytes(vpk[cur + 8..cur + 12].try_into().unwrap()) as usize;
                    let length = u32::from_le_bytes(vpk[cur + 12..cur + 16].try_into().unwrap()) as usize;
                    let term = u16::from_le_bytes(vpk[cur + 16..cur + 18].try_into().unwrap());
                    cur += 18;

                    assert_eq!(preload, 0);
                    assert_eq!(archive_idx, 0x7FFF);
                    assert_eq!(term, 0xFFFF);
                    let slice = &vpk[data_base + offset..data_base + offset + length];
                    assert_eq!(VpkWriter::compute_crc32(slice), crc);
                    let full = if dir == " " {
                        format!("{name}.{ext}")
                    } else {
                        format!("{dir}/{name}.{ext}")
                    };
                    unpacked.insert(full, slice.to_vec());
                }
            }
        }
        assert_eq!(cur, data_base);
        assert_eq!(unpacked.len(), 2);
        assert_eq!(unpacked["addoninfo.txt"], b"\"AddonInfo\" {}");
        assert_eq!(
            unpacked["materials/models/test/body.vmt"],
            b"\"VertexLitGeneric\" {}"
        );
    }

    #[test]
    fn vpk_outer_filename_truncates_safely_at_60_utf8_bytes() {
        // 30 CJK characters = 90 UTF-8 bytes
        let long_cjk = format!("{}.vpk", "示例角色超长名称模组".repeat(3));
        let safe = VpkWriter::sanitize_vpk_filename(&long_cjk);
        assert!(safe.ends_with(".vpk"));
        assert!(safe.len() <= MAX_VPK_FILENAME_UTF8_BYTES);
        assert!(std::str::from_utf8(safe.as_bytes()).is_ok());
        // 56 bytes stem => floor(56 / 3) = 18 CJK chars = 54 bytes + 4 bytes ".vpk" = 58 bytes
        assert_eq!(safe.len(), 58);

        let safe_path = VpkWriter::ensure_safe_vpk_path(Path::new(&format!("/tmp/addons/{long_cjk}")));
        assert_eq!(safe_path.parent(), Some(Path::new("/tmp/addons")));
        assert!(safe_path.file_name().unwrap().to_str().unwrap().len() <= 60);

        assert_eq!(VpkWriter::sanitize_vpk_filename("///:::*?.vpk"), "addon.vpk");
    }
}
