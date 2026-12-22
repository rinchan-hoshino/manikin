//! Persistent content-fingerprinted LRU-24 bake cache stored under `<projectPath>/Library/ManikinCache/`.
//!
//! Enables `<0.3s` instant avatar reloads when Unity project assets have not changed,
//! without launching `Unity.exe`.

use std::fs::{self, File};
use std::io::{self, Read};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::Value;
use sha2::{Digest, Sha256};
use thiserror::Error;
use zip::ZipArchive;

use crate::embedded::BRIDGE_VERSION;
use crate::path_utils::canonicalize_clean;

#[derive(Debug, Error)]
pub enum BakeCacheError {
    #[error("I/O error in UnityBakeCache: {0}")]
    Io(#[from] io::Error),
    #[error("Refusing to cache invalid or mismatched-bridgeVersion bundle '{path}' (expected bridgeVersion={expected_bridge_version}).")]
    InvalidBundle {
        path: String,
        expected_bridge_version: i32,
    },
}

pub struct UnityBakeCache;

impl UnityBakeCache {
    pub const MAX_CACHED_BUNDLES: usize = 24;
    pub const CACHE_FOLDER_NAME: &'static str = "ManikinCache";
    pub const CACHE_HIT_PROGRESS_MESSAGE: &'static str = "命中本地烘焙缓存，秒开完成";

    const TRACKED_ROOT_FILES: [&'static str; 3] = [
        "ProjectSettings/ProjectVersion.txt",
        "Packages/manifest.json",
        "Packages/packages-lock.json",
    ];

    pub fn get_cache_directory(project_root: impl AsRef<Path>) -> PathBuf {
        project_root
            .as_ref()
            .join("Library")
            .join(Self::CACHE_FOLDER_NAME)
    }

    /// Computes a deterministic 24-char lowercase hex SHA-256 prefix covering:
    /// 1) `bridge_version`,
    /// 2) normalized `entry_id`,
    /// 3) ordinal-sorted metadata (`relativePath|length|mtime_ticks`) of
    ///    `ProjectVersion.txt`, `Packages/manifest.json`, `Packages/packages-lock.json`, and all files
    ///    under `Assets/` excluding `Assets/Editor/ManikinAutoBakeTemp/`,
    ///    `Assets/Editor/ManikinBakedExporter.cs(.meta)`, `.DS_Store`, and `Thumbs.db`.
    pub fn compute_fingerprint(
        project_root: impl AsRef<Path>,
        entry_id: Option<&str>,
        bridge_version: i32,
    ) -> String {
        let root = project_root.as_ref();
        let mut records: Vec<(String, u64, u128)> = Vec::with_capacity(256);

        for rel in Self::TRACKED_ROOT_FILES {
            let full = root.join(rel);
            if let Ok(meta) = fs::metadata(&full) {
                if meta.is_file() {
                    records.push((rel.to_owned(), meta.len(), mtime_ticks(&meta)));
                }
            }
        }

        let assets_dir = root.join("Assets");
        if assets_dir.is_dir() {
            collect_asset_records(&assets_dir, "Assets", &mut records);
        }

        records.sort_by(|a, b| a.0.cmp(&b.0));

        let mut hasher = Sha256::new();
        let normalized_entry = entry_id.unwrap_or_default().trim().to_ascii_lowercase();
        append_utf8_line(&mut hasher, &format!("bridge={bridge_version}"));
        append_utf8_line(&mut hasher, &format!("entry={normalized_entry}"));

        for (rel_path, length, ticks) in &records {
            append_utf8_line(&mut hasher, &format!("{rel_path}|{length}|{ticks}"));
        }

        let digest = hasher.finalize();
        let mut hex = String::with_capacity(24);
        for b in &digest[..12] {
            use std::fmt::Write as _;
            let _ = write!(&mut hex, "{b:02x}");
        }
        hex
    }

    pub fn get_cache_file_path(
        project_root: impl AsRef<Path>,
        entry_id: Option<&str>,
        entry_display_name: Option<&str>,
        bridge_version: i32,
    ) -> PathBuf {
        let hash24 = Self::compute_fingerprint(&project_root, entry_id, bridge_version);
        let slug_src = entry_display_name
            .filter(|s| !s.trim().is_empty())
            .or(entry_id);
        let slug = sanitize_slug(slug_src);
        Self::get_cache_directory(project_root).join(format!("{slug}-{hash24}.manikin.zip"))
    }

    pub fn is_valid_cached_bundle(zip_path: impl AsRef<Path>, expected_bridge_version: i32) -> bool {
        Self::try_read_cached_manifest(zip_path, expected_bridge_version).is_some()
    }

    /// Verifies that `zip_path` is a valid zip archive with a readable `manifest.json`
    /// whose `bridgeVersion` equals `expected_bridge_version`.
    /// Returns `Some(avatar_name)` if valid, or `None` if invalid/mismatched.
    pub fn try_read_cached_manifest(
        zip_path: impl AsRef<Path>,
        expected_bridge_version: i32,
    ) -> Option<Option<String>> {
        let zip_path = zip_path.as_ref();
        let meta = fs::metadata(zip_path).ok()?;
        if !meta.is_file() || meta.len() < 22 {
            return None;
        }
        let file = File::open(zip_path).ok()?;
        let mut zip = ZipArchive::new(file).ok()?;
        let mut manifest = zip.by_name("manifest.json").ok()?;
        let mut text = String::new();
        manifest.read_to_string(&mut text).ok()?;
        let root: Value = serde_json::from_str(&text).ok()?;
        let bv = root.get("bridgeVersion")?.as_i64()? as i32;
        if bv != expected_bridge_version {
            return None;
        }
        let avatar_name = root
            .get("avatarName")
            .and_then(Value::as_str)
            .map(ToOwned::to_owned);
        Some(avatar_name)
    }

    /// Attempts to resolve a valid cached `.manikin.zip` for the given Unity project & entry.
    /// Returns `Some((cached_zip_path, cached_avatar_name))` on hit.
    pub fn try_get_cached_bundle(
        project_root: impl AsRef<Path>,
        entry_id: Option<&str>,
        entry_display_name: Option<&str>,
        expected_bridge_version: i32,
    ) -> Option<(PathBuf, Option<String>)> {
        let hash24 = Self::compute_fingerprint(&project_root, entry_id, expected_bridge_version);
        let slug_src = entry_display_name
            .filter(|s| !s.trim().is_empty())
            .or(entry_id);
        let slug = sanitize_slug(slug_src);
        let cache_dir = Self::get_cache_directory(&project_root);
        let primary = cache_dir.join(format!("{slug}-{hash24}.manikin.zip"));
        if let Some(avatar_name) = Self::try_read_cached_manifest(&primary, expected_bridge_version)
        {
            return Some((primary, avatar_name));
        }

        // Fallback: match any cached bundle sharing the exact fingerprint hash suffix
        if cache_dir.is_dir() {
            let suffix = format!("-{hash24}.manikin.zip");
            if let Ok(entries) = fs::read_dir(&cache_dir) {
                for entry in entries.flatten() {
                    let path = entry.path();
                    let matches_suffix = path
                        .file_name()
                        .and_then(|s| s.to_str())
                        .is_some_and(|n| n.ends_with(&suffix));
                    if matches_suffix {
                        if let Some(avatar_name) =
                            Self::try_read_cached_manifest(&path, expected_bridge_version)
                        {
                            return Some((path, avatar_name));
                        }
                    }
                }
            }
        }

        None
    }

    /// Atomically writes `source_zip_path` into `Library/ManikinCache/` via a temporary file
    /// and prunes the oldest bundles if the cache exceeds `max_entries`.
    pub fn store_bundle_atomic(
        project_root: impl AsRef<Path>,
        entry_id: Option<&str>,
        entry_display_name: Option<&str>,
        source_zip_path: impl AsRef<Path>,
        expected_bridge_version: i32,
        max_entries: usize,
    ) -> Result<PathBuf, BakeCacheError> {
        let source_zip_path = source_zip_path.as_ref();
        if !Self::is_valid_cached_bundle(source_zip_path, expected_bridge_version) {
            return Err(BakeCacheError::InvalidBundle {
                path: source_zip_path.display().to_string(),
                expected_bridge_version,
            });
        }

        let cache_path = Self::get_cache_file_path(
            &project_root,
            entry_id,
            entry_display_name,
            expected_bridge_version,
        );
        let cache_dir = cache_path
            .parent()
            .unwrap_or_else(|| Path::new("."))
            .to_path_buf();
        fs::create_dir_all(&cache_dir)?;

        let same_file = canonicalize_clean(source_zip_path)
            .ok()
            .zip(canonicalize_clean(&cache_path).ok())
            .is_some_and(|(a, b)| a == b);

        if !same_file {
            let nonce = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0);
            let tmp_path = cache_dir.join(format!(
                "{}.tmp.{nonce}",
                cache_path
                    .file_name()
                    .and_then(|s| s.to_str())
                    .unwrap_or("cache")
            ));
            let copy_res = fs::copy(source_zip_path, &tmp_path)
                .and_then(|_| fs::rename(&tmp_path, &cache_path));
            if let Err(e) = copy_res {
                let _ = fs::remove_file(&tmp_path);
                return Err(BakeCacheError::Io(e));
            }
        }

        Self::prune_old_entries(&cache_dir, max_entries, Some(&cache_path));
        Ok(cache_path)
    }

    pub fn prune_old_entries(
        cache_dir: impl AsRef<Path>,
        max_entries: usize,
        keep_path: Option<&Path>,
    ) {
        let cache_dir = cache_dir.as_ref();
        if max_entries == 0 || !cache_dir.is_dir() {
            return;
        }
        let Ok(read_dir) = fs::read_dir(cache_dir) else {
            return;
        };

        let keep_canon = keep_path.and_then(|p| canonicalize_clean(p).ok());
        let mut files: Vec<(PathBuf, u128)> = Vec::new();
        for entry in read_dir.flatten() {
            let path = entry.path();
            let is_bundle = path
                .file_name()
                .and_then(|s| s.to_str())
                .is_some_and(|n| n.to_ascii_lowercase().ends_with(".manikin.zip"));
            if !is_bundle {
                continue;
            }
            if let Ok(meta) = entry.metadata() {
                if meta.is_file() {
                    files.push((path, mtime_ticks(&meta)));
                }
            }
        }

        if files.len() <= max_entries {
            return;
        }

        // Newest first
        files.sort_by(|a, b| b.1.cmp(&a.1));

        let mut kept = 0usize;
        for (path, _) in files {
            let is_keep = keep_canon
                .as_ref()
                .zip(canonicalize_clean(&path).ok())
                .is_some_and(|(a, b)| a == &b)
                || keep_path.is_some_and(|k| k == path.as_path());
            if is_keep {
                kept += 1;
                continue;
            }
            if kept < max_entries {
                kept += 1;
                continue;
            }
            let _ = fs::remove_file(&path);
        }
    }

    /// High-level cache-or-bake orchestrator.
    pub fn get_or_bake<F, E>(
        project_root: impl AsRef<Path>,
        entry_id: Option<&str>,
        entry_display_name: Option<&str>,
        force_rebake: bool,
        expected_bridge_version: i32,
        max_entries: usize,
        bake_callback: F,
    ) -> Result<(PathBuf, bool, Option<String>), E>
    where
        F: FnOnce() -> Result<PathBuf, E>,
        E: From<BakeCacheError>,
    {
        if !force_rebake {
            if let Some((cached_path, cached_name)) = Self::try_get_cached_bundle(
                &project_root,
                entry_id,
                entry_display_name,
                expected_bridge_version,
            ) {
                return Ok((cached_path, true, cached_name));
            }
        }

        let baked_path = bake_callback()?;
        let stored_path = Self::store_bundle_atomic(
            &project_root,
            entry_id,
            entry_display_name,
            &baked_path,
            expected_bridge_version,
            max_entries,
        )?;
        let baked_name =
            Self::try_read_cached_manifest(&stored_path, expected_bridge_version).flatten();
        Ok((stored_path, false, baked_name))
    }

    pub fn default_bridge_version() -> i32 {
        BRIDGE_VERSION
    }
}

fn collect_asset_records(dir: &Path, rel_prefix: &str, records: &mut Vec<(String, u64, u128)>) {
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let Ok(ft) = entry.file_type() else {
            continue;
        };
        if ft.is_symlink() {
            continue;
        }
        let name_os = entry.file_name();
        let Some(name) = name_os.to_str() else {
            continue;
        };
        let rel = format!("{rel_prefix}/{name}");
        if ft.is_dir() {
            if !is_excluded_asset_directory(&rel) {
                collect_asset_records(&entry.path(), &rel, records);
            }
        } else if ft.is_file() {
            if name.eq_ignore_ascii_case(".DS_Store") || name.eq_ignore_ascii_case("Thumbs.db") {
                continue;
            }
            if is_excluded_asset_relative_path(&rel) {
                continue;
            }
            if let Ok(meta) = entry.metadata() {
                records.push((rel, meta.len(), mtime_ticks(&meta)));
            }
        }
    }
}

fn is_excluded_asset_directory(rel_dir: &str) -> bool {
    rel_dir.eq_ignore_ascii_case("Assets/Editor/ManikinAutoBakeTemp")
        || rel_dir
            .to_ascii_lowercase()
            .starts_with("assets/editor/manikinautobaketemp/")
}

fn is_excluded_asset_relative_path(rel_path: &str) -> bool {
    let lower = rel_path.to_ascii_lowercase();
    lower.starts_with("assets/editor/manikinautobaketemp/")
        || lower == "assets/editor/manikinbakedexporter.cs"
        || lower == "assets/editor/manikinbakedexporter.cs.meta"
}

fn mtime_ticks(meta: &fs::Metadata) -> u128 {
    meta.modified()
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_nanos())
        .unwrap_or(0)
}

fn append_utf8_line(hasher: &mut Sha256, line: &str) {
    hasher.update(line.as_bytes());
    hasher.update(b"\n");
}

fn sanitize_slug(raw: Option<&str>) -> String {
    let Some(raw) = raw.map(str::trim).filter(|s| !s.is_empty()) else {
        return "avatar".to_owned();
    };
    let mut out = String::with_capacity(raw.len().min(40));
    let mut last_dash = false;
    for ch in raw.chars() {
        if ch.is_alphanumeric() || ch == '_' {
            for lc in ch.to_lowercase() {
                if out.len() < 40 {
                    out.push(lc);
                }
            }
            last_dash = false;
        } else if !last_dash && !out.is_empty() && out.len() < 40 {
            out.push('-');
            last_dash = true;
        }
        if out.len() >= 40 {
            break;
        }
    }
    let trimmed = out.trim_matches('-');
    if trimmed.is_empty() {
        "avatar".to_owned()
    } else {
        trimmed.to_owned()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::importers::baked_importer::ManikinBakedImporter;
    use crate::models::AvatarScene;
    use std::thread;
    use std::time::Duration;

    fn temp_project(label: &str) -> PathBuf {
        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!("manikin_bake_cache_{label}_{nonce}"));
        fs::create_dir_all(dir.join("Assets/Editor")).unwrap();
        fs::create_dir_all(dir.join("ProjectSettings")).unwrap();
        fs::write(
            dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 2022.3.22f1\n",
        )
        .unwrap();
        fs::write(dir.join("Assets/Avatar.prefab"), "%YAML 1.1\n").unwrap();
        dir
    }

    fn make_valid_zip(path: &Path, avatar_name: &str, bridge_version: i32) {
        let scene = AvatarScene {
            name: avatar_name.to_owned(),
            ..AvatarScene::default()
        };
        ManikinBakedImporter::pack_bundle_to_path(&scene, path, bridge_version, true).unwrap();
    }

    #[test]
    fn fingerprint_ignores_bridge_script_and_invalidates_on_asset_change() {
        let proj = temp_project("fp");
        let fp1 = UnityBakeCache::compute_fingerprint(&proj, Some("Scene|Assets/A.unity|Kip"), 23);
        assert_eq!(fp1.len(), 24);

        // Excluded bridge script change does NOT change fingerprint
        fs::write(
            proj.join("Assets/Editor/ManikinBakedExporter.cs"),
            "// bridge v23",
        )
        .unwrap();
        let fp2 = UnityBakeCache::compute_fingerprint(&proj, Some("Scene|Assets/A.unity|Kip"), 23);
        assert_eq!(fp1, fp2);

        // Changing a real asset invalidates the fingerprint
        fs::write(proj.join("Assets/Avatar.prefab"), "%YAML 1.1\n# changed\n").unwrap();
        let fp3 = UnityBakeCache::compute_fingerprint(&proj, Some("Scene|Assets/A.unity|Kip"), 23);
        assert_ne!(fp1, fp3);

        let _ = fs::remove_dir_all(&proj);
    }

    #[test]
    fn lru_cache_stores_hits_and_prunes_oldest_entries() {
        let proj = temp_project("lru");
        let src_dir = proj.join("tmp_src");
        fs::create_dir_all(&src_dir).unwrap();

        let mut stored_paths = Vec::new();
        for i in 0..4 {
            let src = src_dir.join(format!("b{i}.manikin.zip"));
            make_valid_zip(&src, &format!("Ava{i}"), 23);
            let stored = UnityBakeCache::store_bundle_atomic(
                &proj,
                Some(&format!("Scene|Assets/S{i}.unity|Ava{i}")),
                Some(&format!("Ava{i}")),
                &src,
                23,
                2,
            )
            .unwrap();
            stored_paths.push(stored);
            thread::sleep(Duration::from_millis(15));
        }

        let cache_dir = UnityBakeCache::get_cache_directory(&proj);
        let remaining: Vec<_> = fs::read_dir(&cache_dir)
            .unwrap()
            .flatten()
            .filter(|e| {
                e.file_name()
                    .to_str()
                    .is_some_and(|n| n.ends_with(".manikin.zip"))
            })
            .collect();
        assert_eq!(remaining.len(), 2);

        // Latest entry hits cache cleanly
        let hit = UnityBakeCache::try_get_cached_bundle(
            &proj,
            Some("Scene|Assets/S3.unity|Ava3"),
            Some("Ava3"),
            23,
        );
        assert!(hit.is_some());
        assert_eq!(hit.unwrap().1.as_deref(), Some("Ava3"));

        // Mismatched bridge version is rejected
        let bad_zip = src_dir.join("old.manikin.zip");
        make_valid_zip(&bad_zip, "Old", 22);
        assert!(!UnityBakeCache::is_valid_cached_bundle(&bad_zip, 23));

        let _ = fs::remove_dir_all(&proj);
    }
}
