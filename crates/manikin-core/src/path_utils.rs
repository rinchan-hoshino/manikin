//! Path normalization utilities for cross-platform and Windows external tool compatibility.
//!
//! On Windows, `std::fs::canonicalize` returns extended-length verbatim paths prefixed with
//! `\\?\` (e.g. `\\?\D:\projects\avatar` or `\\?\UNC\server\share\avatar`). Many native Windows
//! tools — notably Unity Editor (`-projectPath`) and Source Engine compilers (`nekomdl.exe`) —
//! fail to parse verbatim prefixes. Use [`canonicalize_clean`] and [`strip_windows_verbatim_prefix`]
//! whenever canonicalizing or passing paths to external tools.

use std::fs;
use std::io;
use std::path::{Path, PathBuf};

/// Strips Windows extended-length verbatim path prefixes (`\\?\` and `\\?\UNC\`) when safe:
/// - `\\?\UNC\server\share` -> `\\server\share`
/// - `\\?\C:\foo\bar` -> `C:\foo\bar`
/// - Normal Windows paths, relative paths, Unix paths, and non-drive device paths (`\\?\Volume{...}`)
///   are returned unchanged.
pub fn strip_windows_verbatim_prefix(path: PathBuf) -> PathBuf {
    let Some(raw) = path.to_str() else {
        return path;
    };
    if let Some(rest) = raw.strip_prefix(r"\\?\") {
        if rest.len() >= 4 && rest[..4].eq_ignore_ascii_case(r"UNC\") {
            return PathBuf::from(format!(r"\\{}", &rest[4..]));
        }
        let bytes = rest.as_bytes();
        if bytes.len() >= 2
            && bytes[0].is_ascii_alphabetic()
            && bytes[1] == b':'
            && (bytes.len() == 2 || bytes[2] == b'\\' || bytes[2] == b'/')
        {
            return PathBuf::from(rest);
        }
    }
    path
}

/// Canonicalizes `path` via [`std::fs::canonicalize`] and strips any Windows `\\?\` verbatim
/// prefix via [`strip_windows_verbatim_prefix`].
pub fn canonicalize_clean(path: impl AsRef<Path>) -> io::Result<PathBuf> {
    fs::canonicalize(path).map(strip_windows_verbatim_prefix)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn strips_windows_drive_verbatim_prefix() {
        let input = PathBuf::from(r"\\?\D:\projects\vrchat\SampleAvatar");
        assert_eq!(
            strip_windows_verbatim_prefix(input),
            PathBuf::from(r"D:\projects\vrchat\SampleAvatar")
        );
    }

    #[test]
    fn strips_windows_unc_verbatim_prefix() {
        let input = PathBuf::from(r"\\?\UNC\nas\share\avatar");
        assert_eq!(
            strip_windows_verbatim_prefix(input),
            PathBuf::from(r"\\nas\share\avatar")
        );
    }

    #[test]
    fn leaves_normal_windows_and_unix_paths_untouched() {
        let win = PathBuf::from(r"D:\foo");
        assert_eq!(strip_windows_verbatim_prefix(win.clone()), win);

        let unix = PathBuf::from("/Users/example/foo");
        assert_eq!(strip_windows_verbatim_prefix(unix.clone()), unix);

        let rel = PathBuf::from("Assets/Scenes/Main.unity");
        assert_eq!(strip_windows_verbatim_prefix(rel.clone()), rel);
    }
}
