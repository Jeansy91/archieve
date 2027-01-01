//! Tells which folders share a drive.

use std::path::Path;

/// False if it cannot be told.
#[cfg(unix)]
pub fn same(a: &Path, b: &Path) -> bool {
    use std::{fs, os::unix::fs::MetadataExt};

    // A folder that does not exist yet would be on the drive of what is above it.
    let device = |path: &Path| {
        let mut above = path.ancestors();
        above.find_map(|p| fs::metadata(p).ok()).map(|m| m.dev())
    };
    matches!((device(a), device(b)), (Some(a), Some(b)) if a == b)
}

/// False if it cannot be told.
#[cfg(windows)]
pub fn same(a: &Path, b: &Path) -> bool {
    matches!((volume(a), volume(b)), (Some(a), Some(b)) if a == b)
}

/// The root of the drive, or the share, that the folder is on.
#[cfg(windows)]
fn volume(folder: &Path) -> Option<String> {
    use std::{
        os::windows::ffi::{OsStrExt, OsStringExt},
        path::Component,
    };
    use windows_sys::Win32::Storage::FileSystem::GetVolumePathNameW;

    let mut above = folder.ancestors();
    // Resolves mapped network drives to their share.
    let real = above.find_map(|p| std::fs::canonicalize(p).ok());
    let root = real.and_then(|real| {
        let path: Vec<u16> = real.as_os_str().encode_wide().chain([0]).collect();
        let mut root = vec![0u16; path.len().max(260)];
        // SAFETY: the path ends in zero, and the length given is that of the buffer.
        let found =
            unsafe { GetVolumePathNameW(path.as_ptr(), root.as_mut_ptr(), root.len() as u32) };
        let length = root.iter().position(|c| *c == 0)?;
        (found != 0).then(|| std::ffi::OsString::from_wide(&root[..length]))
    });
    // A drive that is not reachable only has what the path says.
    let root = root.or_else(|| match folder.components().next()? {
        Component::Prefix(prefix) => Some(prefix.as_os_str().to_owned()),
        _ => None,
    })?;
    Some(plain(&root.to_string_lossy()))
}

/// The different ways Windows writes the same root, made equal.
#[cfg(any(windows, test))]
fn plain(root: &str) -> String {
    let root = match root.strip_prefix(r"\\?\UNC\") {
        Some(share) => format!(r"\\{share}"),
        None => root.strip_prefix(r"\\?\").unwrap_or(root).to_owned(),
    };
    root.trim_end_matches('\\').to_lowercase()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn folders_on_one_drive_are_recognised() {
        let temp = std::env::temp_dir();
        // Neither of them has to exist.
        assert!(same(
            &temp.join("archieve-none/a"),
            &temp.join("archieve-none/b")
        ));
        #[cfg(target_os = "linux")]
        assert!(!same(Path::new("/proc"), &temp));
    }

    #[test]
    fn roots_are_compared_however_they_are_written() {
        assert_eq!(plain(r"\\?\C:\"), plain("c:"));
        assert_eq!(plain(r"\\?\UNC\Server\Games\"), plain(r"\\server\games"));
        assert_ne!(plain(r"C:\"), plain(r"D:\"));
    }
}
