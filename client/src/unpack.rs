//! Unpacks ZIP and 7z archives. Nothing is written outside of the target folder, and links are left out.

use std::{
    fs::{self, File},
    io::{self, Read, Write},
    path::{Path, PathBuf},
};

use sevenz_rust2::{ArchiveReader, EntryDecision, Password};
use zip::ZipArchive;

pub const STOPPED: &str = "stopped";

/// `progress` gets the number of bytes written since the last call, and returns false to stop.
pub fn unpack(
    archive: &Path,
    target: &Path,
    progress: &mut dyn FnMut(u64) -> bool,
) -> io::Result<()> {
    let is_zip = archive
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("zip"));
    if is_zip {
        unpack_zip(archive, target, progress)
    } else {
        unpack_7z(archive, target, progress)
    }
}

/// How many bytes it will take on the disk.
pub fn unpacked_size(archive: &Path) -> io::Result<u64> {
    let is_zip = archive
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("zip"));
    if is_zip {
        let size = ZipArchive::new(File::open(archive)?)?.decompressed_size();
        return Ok(size.and_then(|s| s.try_into().ok()).unwrap_or(0));
    }
    let content = sevenz_rust2::Archive::open(archive).map_err(io::Error::other)?;
    Ok(content.files.iter().map(|f| f.size).sum())
}

fn unpack_zip(
    archive: &Path,
    target: &Path,
    progress: &mut dyn FnMut(u64) -> bool,
) -> io::Result<()> {
    let mut content = ZipArchive::new(io::BufReader::new(File::open(archive)?))?;
    for index in 0..content.len() {
        let mut entry = content.by_index(index)?;
        if entry.is_symlink() {
            continue;
        }
        let path = inside(target, &entry.name()?).ok_or_else(unsafe_name)?;
        if entry.is_dir() {
            fs::create_dir_all(path)?;
        } else {
            write(&mut entry, &path, progress)?;
        }
    }
    Ok(())
}

fn unpack_7z(
    archive: &Path,
    target: &Path,
    progress: &mut dyn FnMut(u64) -> bool,
) -> io::Result<()> {
    // The library wraps errors, so the first own one is kept here.
    let mut failure = None;
    let result = ArchiveReader::open(archive, Password::empty())
        .map_err(io::Error::other)?
        .for_each_entries_with_decision(|entry, data| {
            let is_link = entry.has_windows_attributes && is_link(entry.windows_attributes);
            let result = match inside(target, entry.name()) {
                None => Err(unsafe_name()),
                Some(_) if is_link || entry.is_anti_item => Ok(()),
                Some(path) if entry.is_directory() => fs::create_dir_all(path),
                Some(path) => write(data, &path, progress),
            };
            Ok(match result {
                Ok(()) => EntryDecision::Continue,
                Err(e) => {
                    failure = Some(e);
                    EntryDecision::Stop
                }
            })
        });
    match failure {
        Some(e) => Err(e),
        None => result.map_err(io::Error::other),
    }
}

/// A reparse point of Windows, or a link of Unix, whose mode is in the upper half.
fn is_link(attributes: u32) -> bool {
    attributes & 0x400 != 0 || (attributes & 0x8000 != 0 && attributes >> 28 == 0xA)
}

fn write(
    data: &mut dyn Read,
    path: &Path,
    progress: &mut dyn FnMut(u64) -> bool,
) -> io::Result<()> {
    if let Some(folder) = path.parent() {
        fs::create_dir_all(folder)?;
    }
    let mut file = File::create(path)?;
    let mut buffer = vec![0; 256 << 10];
    loop {
        let length = data.read(&mut buffer)?;
        if length == 0 {
            return Ok(());
        }
        file.write_all(&buffer[..length])?;
        if !progress(length as u64) {
            return Err(io::Error::other(STOPPED));
        }
    }
}

fn unsafe_name() -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, "unsafe name in the archive")
}

/// The place of a file in `root`. Names come from archives and servers, so they may not lead out of it.
pub fn inside(root: &Path, name: &str) -> Option<PathBuf> {
    let mut path = root.to_path_buf();
    let mut is_empty = true;
    for part in name.trim_end_matches(['/', '\\']).split(['/', '\\']) {
        match part {
            "." => continue,
            "" | ".." => return None,
            // Windows drops them, so ".. " would lead out as well.
            _ if part.ends_with(['.', ' ']) || is_device(part) => return None,
            // "C:" would be a drive, and "a.txt:b" a hidden stream.
            _ if part.contains(':') || part.contains(char::is_control) => return None,
            _ => path.push(part),
        }
        is_empty = false;
    }
    (!is_empty).then_some(path)
}

/// Names that Windows takes for a device, whatever the ending.
pub fn is_device(name: &str) -> bool {
    let stem = name.split('.').next().unwrap_or(name);
    let stem = stem.trim_end_matches(' ').to_ascii_uppercase();
    match stem.as_str() {
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$" => true,
        _ => stem
            .strip_prefix("COM")
            .or_else(|| stem.strip_prefix("LPT"))
            .is_some_and(|n| {
                let mut n = n.chars();
                matches!(n.next(), Some('0'..='9' | '¹' | '²' | '³')) && n.next().is_none()
            }),
    }
}

#[cfg(test)]
pub mod tests {
    use super::*;
    use std::io::Cursor;

    pub fn zip(files: &[(&str, &[u8])]) -> Vec<u8> {
        let mut writer = zip::ZipWriter::new(Cursor::new(Vec::new()));
        for (name, bytes) in files {
            writer
                .start_file(*name, zip::write::SimpleFileOptions::default())
                .unwrap();
            writer.write_all(bytes).unwrap();
        }
        writer.finish().unwrap().into_inner()
    }

    fn folder(name: &str) -> PathBuf {
        let path = std::env::temp_dir().join(format!("archieve-{}-{name}", std::process::id()));
        fs::create_dir_all(&path).unwrap();
        path
    }

    #[test]
    fn names_never_lead_out_of_the_folder() {
        let root = Path::new("root");
        assert_eq!(
            inside(root, r"bin\a/b.exe").unwrap(),
            root.join("bin").join("a").join("b.exe")
        );
        assert_eq!(inside(root, "./data/").unwrap(), root.join("data"));
        for wrong in [
            "",
            ".",
            "..",
            "/etc",
            "a/../../b",
            r"\\nas\x",
            "C:/x",
            "a:b",
            "a//b",
            "a\0",
            "a/.. /b",
            "...",
            "a./b",
            "b ",
            "CON",
            "a/nul.txt",
            "Com1",
            "com0",
            "COM¹",
            "lpt².txt",
            "Lpt³",
            "lpt9.tar.gz",
            "aux .c",
            "conin$",
            "CONOUT$",
        ] {
            assert_eq!(inside(root, wrong), None, "{wrong:?}");
        }
        for fine in ["console", "com10", "com⁴", "nullable.txt", ".hidden"] {
            assert_eq!(inside(root, fine), Some(root.join(fine)), "{fine}");
        }
    }

    #[test]
    fn zip_archives_are_unpacked() {
        let folder = folder("zip");
        let archive = folder.join("v1.ZIP");
        fs::write(&archive, zip(&[("a.txt", b"eins"), ("b/c.txt", b"zwei")])).unwrap();
        let mut written = 0;
        unpack(&archive, &folder.join("game"), &mut |n| {
            written += n;
            true
        })
        .unwrap();
        assert_eq!(written, 8);
        assert_eq!(unpacked_size(&archive).unwrap(), 8);
        assert_eq!(fs::read(folder.join("game/b/c.txt")).unwrap(), b"zwei");

        let stopped = unpack(&archive, &folder.join("other"), &mut |_| false).unwrap_err();
        assert_eq!(stopped.to_string(), STOPPED);

        fs::write(&archive, zip(&[("../boese.txt", b"x")])).unwrap();
        assert!(unpack(&archive, &folder.join("game"), &mut |_| true).is_err());
        assert!(!folder.join("boese.txt").exists());
    }

    /// Made with 7-Zip: "a.txt" and "b/c.txt", both with LZMA2.
    const SEVEN_ZIP: &[u8] = include_bytes!("../tests/two-files.7z");

    #[test]
    fn seven_zip_archives_are_unpacked() {
        let folder = folder("7z");
        let archive = folder.join("v1.7z");
        fs::write(&archive, SEVEN_ZIP).unwrap();
        unpack(&archive, &folder.join("game"), &mut |_| true).unwrap();
        assert_eq!(fs::read(folder.join("game/a.txt")).unwrap(), b"eins\n");
        assert_eq!(fs::read(folder.join("game/b/c.txt")).unwrap(), b"zwei\n");
        assert_eq!(unpacked_size(&archive).unwrap(), 10);

        let mut damaged = SEVEN_ZIP.to_vec();
        damaged[36] ^= 0xFF;
        fs::write(&archive, damaged).unwrap();
        assert!(unpack(&archive, &folder.join("game"), &mut |_| true).is_err());
    }
}
