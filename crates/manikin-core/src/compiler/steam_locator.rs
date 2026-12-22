//! Cross-drive Steam, Left 4 Dead 2, Authoring Tools (`studiomdl.exe`, `vpk.exe`),
//! `pak01_dir.vpk`, and `nekomdl.exe` locator.

use std::collections::HashSet;
use std::fs;
use std::path::{Path, PathBuf};

use once_cell::sync::Lazy;
use regex::Regex;
use serde::{Deserialize, Serialize};

static VDF_PATH_REGEX: Lazy<Regex> =
    Lazy::new(|| Regex::new(r#"(?i)"path"\s+"([^"]+)""#).expect("valid vdf path regex"));
static LEGACY_VDF_PATH_REGEX: Lazy<Regex> =
    Lazy::new(|| Regex::new(r#"(?m)^\s*"\d+"\s+"([^"]+)""#).expect("valid legacy vdf regex"));

/// Discovered Steam & Left 4 Dead 2 paths and compiler executables.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct L4d2EnvironmentInfo {
    pub steam_root_path: Option<String>,
    pub steam_library_paths: Vec<String>,
    pub l4d2_root_path: Option<String>,
    pub left4dead2_game_dir: Option<String>,
    pub pak01_dir_vpk_path: Option<String>,
    pub addons_dir: Option<String>,
    pub studio_mdl_path: Option<String>,
    pub vpk_exe_path: Option<String>,
    pub neko_mdl_path: Option<String>,
}

impl L4d2EnvironmentInfo {
    pub fn has_l4d2(&self) -> bool {
        self.left4dead2_game_dir
            .as_deref()
            .is_some_and(|p| Path::new(p).is_dir())
    }

    pub fn has_pak01_dir_vpk(&self) -> bool {
        self.pak01_dir_vpk_path
            .as_deref()
            .is_some_and(|p| Path::new(p).is_file())
    }

    pub fn has_studio_mdl(&self) -> bool {
        self.studio_mdl_path
            .as_deref()
            .is_some_and(|p| Path::new(p).is_file())
    }

    pub fn has_vpk_exe(&self) -> bool {
        self.vpk_exe_path
            .as_deref()
            .is_some_and(|p| Path::new(p).is_file())
    }

    pub fn has_neko_mdl(&self) -> bool {
        self.neko_mdl_path
            .as_deref()
            .is_some_and(|p| Path::new(p).is_file())
    }

    pub fn can_compile(&self) -> bool {
        self.has_l4d2() && (self.has_studio_mdl() || self.has_neko_mdl())
    }
}

/// Cross-platform Steam, Left 4 Dead 2, Authoring Tools (`studiomdl.exe`, `vpk.exe`),
/// and `nekomdl.exe` locator.
pub struct SteamLocator;

impl SteamLocator {
    /// Locates Steam libraries, the Left 4 Dead 2 installation, `pak01_dir.vpk`,
    /// `studiomdl.exe`, `vpk.exe`, and `nekomdl.exe`.
    pub fn locate(
        custom_l4d2_root: Option<&Path>,
        custom_nekomdl_path: Option<&Path>,
    ) -> L4d2EnvironmentInfo {
        let steam_root = Self::find_steam_root();
        let mut libraries: Vec<PathBuf> = Vec::new();
        let mut seen_libs: HashSet<String> = HashSet::new();

        let mut add_library = |p: PathBuf| {
            let norm = normalize_dir_key(&p);
            if !norm.is_empty() && seen_libs.insert(norm) && p.is_dir() {
                libraries.push(p);
            }
        };

        if let Some(ref root) = steam_root {
            add_library(root.clone());
            let vdf_path = root.join("steamapps").join("libraryfolders.vdf");
            if let Ok(content) = fs::read_to_string(&vdf_path) {
                for lib in Self::parse_library_folders_vdf(&content) {
                    add_library(PathBuf::from(lib));
                }
            }
        }

        #[cfg(windows)]
        {
            for letter in b'C'..=b'Z' {
                let drive = format!("{}:\\", letter as char);
                let drive_path = PathBuf::from(&drive);
                if !drive_path.is_dir() {
                    continue;
                }
                add_library(drive_path.join("Steam"));
                add_library(drive_path.join("SteamLibrary"));
                add_library(drive_path.join("Games").join("Steam"));
                add_library(drive_path.join("Games").join("SteamLibrary"));
                add_library(drive_path.join("Program Files (x86)").join("Steam"));
                add_library(drive_path.join("Program Files").join("Steam"));
            }
        }

        let l4d2_root = Self::resolve_l4d2_root(custom_l4d2_root, &libraries);
        let game_dir = l4d2_root.as_ref().map(|r| r.join("left4dead2"));
        let pak01_dir_vpk = game_dir.as_ref().map(|g| g.join("pak01_dir.vpk"));
        let addons_dir = game_dir.as_ref().map(|g| g.join("addons"));
        let studio_mdl = l4d2_root.as_ref().map(|r| r.join("bin").join("studiomdl.exe"));
        let vpk_exe = l4d2_root.as_ref().map(|r| r.join("bin").join("vpk.exe"));
        let neko_mdl = Self::find_neko_mdl(custom_nekomdl_path, l4d2_root.as_deref());

        L4d2EnvironmentInfo {
            steam_root_path: steam_root.map(path_to_string),
            steam_library_paths: libraries.into_iter().map(path_to_string).collect(),
            l4d2_root_path: l4d2_root.map(path_to_string),
            left4dead2_game_dir: game_dir.filter(|p| p.is_dir()).map(path_to_string),
            pak01_dir_vpk_path: pak01_dir_vpk.filter(|p| p.is_file()).map(path_to_string),
            addons_dir: addons_dir.map(path_to_string),
            studio_mdl_path: studio_mdl.filter(|p| p.is_file()).map(path_to_string),
            vpk_exe_path: vpk_exe.filter(|p| p.is_file()).map(path_to_string),
            neko_mdl_path: neko_mdl.map(path_to_string),
        }
    }

    /// Parses both modern (`"path" "..."`) and legacy (`"1" "..."`) Steam `libraryfolders.vdf` files.
    pub fn parse_library_folders_vdf(vdf_content: &str) -> Vec<String> {
        let mut results = Vec::new();
        let mut seen = HashSet::new();

        let mut try_add = |raw: &str| {
            let unescaped = raw.replace("\\\\", "\\").trim().to_owned();
            if unescaped.len() < 2 {
                return;
            }
            if !unescaped.contains('\\') && !unescaped.contains('/') {
                return;
            }
            let key = unescaped.to_ascii_lowercase();
            if seen.insert(key) {
                results.push(unescaped);
            }
        };

        for caps in VDF_PATH_REGEX.captures_iter(vdf_content) {
            if let Some(m) = caps.get(1) {
                try_add(m.as_str());
            }
        }
        for caps in LEGACY_VDF_PATH_REGEX.captures_iter(vdf_content) {
            if let Some(m) = caps.get(1) {
                try_add(m.as_str());
            }
        }
        results
    }

    fn find_steam_root() -> Option<PathBuf> {
        if let Ok(env_root) = std::env::var("STEAM_ROOT") {
            let p = PathBuf::from(env_root.trim());
            if p.is_dir() {
                return Some(p);
            }
        }

        #[cfg(windows)]
        {
            if let Some(reg_path) = read_steam_path_from_registry() {
                let p = PathBuf::from(&reg_path);
                if p.is_dir() {
                    return Some(p);
                }
            }

            for letter in b'C'..=b'Z' {
                let drive = PathBuf::from(format!("{}:\\", letter as char));
                if !drive.is_dir() {
                    continue;
                }
                for rel in [
                    "Program Files (x86)\\Steam",
                    "Program Files\\Steam",
                    "Games\\Steam",
                    "Steam",
                ] {
                    let cand = drive.join(rel);
                    if cand.join("steam.exe").is_file()
                        || cand.join("steamapps").join("libraryfolders.vdf").is_file()
                    {
                        return Some(cand);
                    }
                }
            }
            None
        }

        #[cfg(target_os = "macos")]
        {
            let home = std::env::var_os("HOME").map(PathBuf::from)?;
            let mac_steam = home
                .join("Library")
                .join("Application Support")
                .join("Steam");
            mac_steam.is_dir().then_some(mac_steam)
        }

        #[cfg(all(not(windows), not(target_os = "macos")))]
        {
            let home = std::env::var_os("HOME").map(PathBuf::from)?;
            for cand in [
                home.join(".steam").join("steam"),
                home.join(".local").join("share").join("Steam"),
            ] {
                if cand.is_dir() {
                    return Some(cand);
                }
            }
            None
        }
    }

    fn resolve_l4d2_root(
        custom_l4d2_root: Option<&Path>,
        libraries: &[PathBuf],
    ) -> Option<PathBuf> {
        if let Some(custom) = custom_l4d2_root {
            let trimmed = custom
                .to_string_lossy()
                .trim()
                .trim_end_matches(['/', '\\'])
                .to_owned();
            if !trimmed.is_empty() {
                let norm = PathBuf::from(&trimmed);
                if norm.join("left4dead2").is_dir() {
                    return Some(norm);
                }
                if norm
                    .file_name()
                    .and_then(|s| s.to_str())
                    .is_some_and(|n| n.eq_ignore_ascii_case("left4dead2"))
                {
                    if let Some(parent) = norm.parent() {
                        if parent.join("left4dead2").is_dir() {
                            return Some(parent.to_path_buf());
                        }
                    }
                }
            }
        }

        for lib in libraries {
            let cand = lib.join("steamapps").join("common").join("Left 4 Dead 2");
            if cand.join("left4dead2").is_dir() {
                return Some(cand);
            }
        }
        None
    }

    fn find_neko_mdl(
        custom_nekomdl_path: Option<&Path>,
        l4d2_root: Option<&Path>,
    ) -> Option<PathBuf> {
        if let Some(custom) = custom_nekomdl_path {
            if custom.is_file() {
                return Some(custom.to_path_buf());
            }
        }

        if let Ok(env_var) = std::env::var("NEKOMDL_PATH") {
            let p = PathBuf::from(env_var.trim());
            if p.is_file() {
                return Some(p);
            }
        }

        let mut candidates = Vec::new();
        if let Ok(exe) = std::env::current_exe() {
            if let Some(base_dir) = exe.parent() {
                candidates.push(base_dir.join("tools").join("nekomdl.exe"));
                candidates.push(base_dir.join("tools").join("nekomdl").join("nekomdl.exe"));
                candidates.push(base_dir.join("nekomdl.exe"));
            }
        }
        if let Some(root) = l4d2_root {
            candidates.push(root.join("bin").join("nekomdl.exe"));
        }

        for cand in candidates {
            if cand.is_file() {
                return Some(cand);
            }
        }

        if let Some(path_env) = std::env::var_os("PATH") {
            for dir in std::env::split_paths(&path_env) {
                let cand = dir.join("nekomdl.exe");
                if cand.is_file() {
                    return Some(cand);
                }
            }
        }
        None
    }
}

#[cfg(windows)]
fn read_steam_path_from_registry() -> Option<String> {
    const HKEY_CURRENT_USER: isize = 0x8000_0001u32 as isize;
    const HKEY_LOCAL_MACHINE: isize = 0x8000_0002u32 as isize;
    const KEY_READ: u32 = 0x0002_0019;
    const ERROR_SUCCESS: i32 = 0;
    const REG_SZ: u32 = 1;
    const REG_EXPAND_SZ: u32 = 2;

    #[link(name = "advapi32")]
    extern "system" {
        fn RegOpenKeyExW(
            hkey: isize,
            sub_key: *const u16,
            options: u32,
            sam_desired: u32,
            result: *mut isize,
        ) -> i32;
        fn RegQueryValueExW(
            hkey: isize,
            value_name: *const u16,
            reserved: *mut u32,
            value_type: *mut u32,
            data: *mut u8,
            data_len: *mut u32,
        ) -> i32;
        fn RegCloseKey(hkey: isize) -> i32;
    }

    fn query_string(root: isize, sub_key: &str, value_name: &str) -> Option<String> {
        let sub_key_w: Vec<u16> = sub_key.encode_utf16().chain(std::iter::once(0)).collect();
        let value_name_w: Vec<u16> = value_name
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();

        let mut hkey: isize = 0;
        let open_rc = unsafe {
            RegOpenKeyExW(root, sub_key_w.as_ptr(), 0, KEY_READ, &mut hkey)
        };
        if open_rc != ERROR_SUCCESS {
            return None;
        }

        let mut value_type: u32 = 0;
        let mut byte_len: u32 = 0;
        let size_rc = unsafe {
            RegQueryValueExW(
                hkey,
                value_name_w.as_ptr(),
                std::ptr::null_mut(),
                &mut value_type,
                std::ptr::null_mut(),
                &mut byte_len,
            )
        };

        let result = if size_rc == ERROR_SUCCESS
            && (value_type == REG_SZ || value_type == REG_EXPAND_SZ)
            && byte_len >= 2
        {
            let mut buf = vec![0u16; (byte_len as usize).div_ceil(2)];
            let mut actual_len = (buf.len() * 2) as u32;
            let read_rc = unsafe {
                RegQueryValueExW(
                    hkey,
                    value_name_w.as_ptr(),
                    std::ptr::null_mut(),
                    &mut value_type,
                    buf.as_mut_ptr() as *mut u8,
                    &mut actual_len,
                )
            };
            if read_rc == ERROR_SUCCESS {
                let word_count = (actual_len as usize) / 2;
                let slice = &buf[..word_count.min(buf.len())];
                let end = slice.iter().position(|&c| c == 0).unwrap_or(slice.len());
                let decoded = String::from_utf16_lossy(&slice[..end]);
                let trimmed = decoded.trim();
                if trimmed.is_empty() {
                    None
                } else {
                    Some(trimmed.to_owned())
                }
            } else {
                None
            }
        } else {
            None
        };

        unsafe {
            RegCloseKey(hkey);
        }
        result
    }

    if let Some(p1) = query_string(HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath") {
        return Some(p1.replace('/', "\\"));
    }
    if let Some(p2) = query_string(
        HKEY_LOCAL_MACHINE,
        r"SOFTWARE\WOW6432Node\Valve\Steam",
        "InstallPath",
    ) {
        return Some(p2);
    }
    query_string(HKEY_LOCAL_MACHINE, r"SOFTWARE\Valve\Steam", "InstallPath")
}

fn path_to_string(p: PathBuf) -> String {
    p.to_string_lossy().into_owned()
}

fn normalize_dir_key(p: &Path) -> String {
    p.to_string_lossy()
        .trim()
        .trim_end_matches(['/', '\\'])
        .to_ascii_lowercase()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn unique_temp_dir(label: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!(
            "manikin_steam_locator_test_{label}_{}_{nanos}",
            std::process::id()
        ));
        fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    #[test]
    fn parses_modern_and_legacy_libraryfolders_vdf() {
        let vdf = r#"
        "libraryfolders"
        {
            "0"
            {
                "path"      "C:\\Program Files (x86)\\Steam"
            }
            "1"
            {
                "path"      "D:\\Games\\SteamLibrary"
            }
            "2"     "E:\\LegacySteam"
        }
        "#;

        let libs = SteamLocator::parse_library_folders_vdf(vdf);
        assert_eq!(libs.len(), 3);
        assert_eq!(libs[0], r"C:\Program Files (x86)\Steam");
        assert_eq!(libs[1], r"D:\Games\SteamLibrary");
        assert_eq!(libs[2], r"E:\LegacySteam");
    }

    #[test]
    fn locates_custom_l4d2_root_including_pak01_dir_vpk_and_compilers() {
        let root = unique_temp_dir("custom_l4d2");
        let game_dir = root.join("left4dead2");
        let bin_dir = root.join("bin");
        fs::create_dir_all(game_dir.join("addons")).unwrap();
        fs::create_dir_all(&bin_dir).unwrap();

        let pak01 = game_dir.join("pak01_dir.vpk");
        let studiomdl = bin_dir.join("studiomdl.exe");
        let vpk_exe = bin_dir.join("vpk.exe");
        let nekomdl = bin_dir.join("nekomdl.exe");
        fs::write(&pak01, b"vpk").unwrap();
        fs::write(&studiomdl, b"exe").unwrap();
        fs::write(&vpk_exe, b"exe").unwrap();
        fs::write(&nekomdl, b"exe").unwrap();

        // Works both when passing L4D2 root and when passing the inner left4dead2 dir.
        let env = SteamLocator::locate(Some(&game_dir), None);
        assert!(env.has_l4d2());
        assert!(env.has_pak01_dir_vpk());
        assert!(env.has_studio_mdl());
        assert!(env.has_vpk_exe());
        assert!(env.has_neko_mdl());
        assert!(env.can_compile());
        assert_eq!(
            env.pak01_dir_vpk_path.as_deref(),
            Some(pak01.to_string_lossy().as_ref())
        );

        let _ = fs::remove_dir_all(&root);
    }
}
