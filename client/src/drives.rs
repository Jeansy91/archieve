//! The drives of this computer, and which folders share one.

use std::{
    path::{Path, PathBuf},
    sync::mpsc,
    thread,
    time::{Duration, Instant},
};

use serde::Serialize;

/// A network drive can take very long to answer.
const PATIENCE: Duration = Duration::from_secs(8);

#[derive(Clone, Debug, Serialize)]
pub struct Drive {
    pub root: PathBuf,
    /// The label of the volume, if it has one.
    pub name: Option<String>,
    /// Where its games would go.
    pub folder: PathBuf,
    /// Bytes.
    pub free: u64,
    pub total: u64,
}

/// The drive of one folder.
#[derive(Clone, Debug, Serialize)]
pub struct DriveSpace {
    pub root: PathBuf,
    /// The label of the volume, if it has one.
    pub name: Option<String>,
    /// Bytes.
    pub free: u64,
    pub total: u64,
}

/// The drive that the folder is on. None if it cannot be reached in time.
pub fn of(folder: &Path) -> Option<DriveSpace> {
    gather(vec![folder.to_owned()], locate).pop()
}

/// The drives that games can go on. Those that do not answer in time are left out.
pub fn list() -> Vec<Drive> {
    #[cfg(windows)]
    let mut drives = gather(candidates(), query);
    #[cfg(unix)]
    let mut drives = one_per_device(gather(candidates(), query));
    drives.sort_by(|a, b| a.root.cmp(&b.root));
    drives
}

/// A device can be mounted more than once. The shortest mount point stands for it.
#[cfg(unix)]
fn one_per_device(mut found: Vec<Found>) -> Vec<Drive> {
    found.sort_by(|a, b| {
        let length = |f: &Found| f.drive.root.as_os_str().len();
        length(a)
            .cmp(&length(b))
            .then_with(|| a.drive.root.cmp(&b.drive.root))
    });
    let mut drives: Vec<(u64, Drive)> = Vec::new();
    let mut homes = Vec::new();
    for Found {
        device,
        home,
        drive,
    } in found
    {
        homes.extend(home.map(|home| (device, home)));
        if !drives.iter().any(|(d, _)| *d == device) {
            drives.push((device, drive));
        }
    }
    for (device, home) in homes {
        // The home folder can be on another device than the mount that holds it.
        if let Some((_, drive)) = drives.iter_mut().find(|(d, _)| *d == device)
            && same(&home, &drive.root)
        {
            drive.folder = home.join("Archieve");
        }
    }
    drives.into_iter().map(|(_, drive)| drive).collect()
}

/// Asks about each in its own thread, so that none holds up the others.
fn gather<C, A>(candidates: Vec<C>, ask: fn(C) -> Option<A>) -> Vec<A>
where
    C: Send + 'static,
    A: Send + 'static,
{
    let (sender, receiver) = mpsc::channel();
    for candidate in candidates {
        let sender = sender.clone();
        thread::spawn(move || {
            let _ = sender.send(ask(candidate));
        });
    }
    drop(sender);
    let deadline = Instant::now() + PATIENCE;
    let mut answers = Vec::new();
    while let Ok(answer) = receiver.recv_timeout(deadline.saturating_duration_since(Instant::now()))
    {
        answers.extend(answer);
    }
    answers
}

/// Free and total bytes. None if they cannot be read, or there is no room at all.
fn space(root: &Path) -> Option<(u64, u64)> {
    let stats = fs4::statvfs(root).ok()?;
    (stats.total_space() > 0).then(|| (stats.available_space(), stats.total_space()))
}

#[cfg(windows)]
fn candidates() -> Vec<PathBuf> {
    use windows_sys::Win32::Storage::FileSystem::GetLogicalDrives;

    // SAFETY: takes nothing and only returns the letters in use, one bit each.
    let letters = unsafe { GetLogicalDrives() };
    (0..26u8)
        .filter(|i| letters & (1 << i) != 0)
        .map(|i| PathBuf::from(format!("{}:\\", char::from(b'A' + i))))
        .collect()
}

/// An empty card reader must not ask the user for a disk.
#[cfg(windows)]
fn fail_silently() {
    use windows_sys::Win32::System::Diagnostics::Debug::{
        SEM_FAILCRITICALERRORS, SetThreadErrorMode,
    };

    // SAFETY: only changes this thread, and the old mode is not wanted.
    unsafe { SetThreadErrorMode(SEM_FAILCRITICALERRORS, std::ptr::null_mut()) };
}

#[cfg(windows)]
fn query(root: PathBuf) -> Option<Drive> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::{
        Storage::FileSystem::GetDriveTypeW,
        System::WindowsProgramming::{DRIVE_FIXED, DRIVE_REMOTE, DRIVE_REMOVABLE},
    };

    fail_silently();
    let path: Vec<u16> = root.as_os_str().encode_wide().chain([0]).collect();
    // SAFETY: the path ends in zero.
    let kind = unsafe { GetDriveTypeW(path.as_ptr()) };
    if ![DRIVE_FIXED, DRIVE_REMOVABLE, DRIVE_REMOTE].contains(&kind) {
        return None;
    }
    let (free, total) = space(&root)?;
    Some(Drive {
        name: label(&root),
        folder: root.join("Archieve"),
        root,
        free,
        total,
    })
}

/// The root has to end in a backslash.
#[cfg(windows)]
fn label(root: &Path) -> Option<String> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::GetVolumeInformationW;

    let path: Vec<u16> = root.as_os_str().encode_wide().chain([0]).collect();
    let mut label = [0u16; 261];
    // SAFETY: the path ends in zero, the length given is that of the buffer, and the rest
    // is not asked for.
    let found = unsafe {
        GetVolumeInformationW(
            path.as_ptr(),
            label.as_mut_ptr(),
            label.len() as u32,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            0,
        )
    };
    let length = label.iter().position(|c| *c == 0).unwrap_or(0);
    let name = String::from_utf16_lossy(&label[..length]);
    (found != 0 && !name.is_empty()).then_some(name)
}

#[cfg(windows)]
fn locate(folder: PathBuf) -> Option<DriveSpace> {
    fail_silently();
    if !folder.is_dir() {
        return None;
    }
    let volume = volume_root(&folder)?;
    let root = PathBuf::from(shown_root(
        &folder.to_string_lossy(),
        &volume.to_string_lossy(),
    ));
    // Windows wants the backslash after a share too.
    let asked = match root.to_string_lossy() {
        shown if shown.ends_with('\\') => root.clone(),
        shown => PathBuf::from(format!("{shown}\\")),
    };
    let (free, total) = space(&asked)?;
    Some(DriveSpace {
        name: label(&asked),
        root,
        free,
        total,
    })
}

/// The root as the user knows it: the letter of the folder's path even for a mapped drive,
/// otherwise that of the volume, or the share.
#[cfg(any(windows, test))]
fn shown_root(folder: &str, volume: &str) -> String {
    let letter = |path: &str| match path.as_bytes() {
        [letter, b':', ..] if letter.is_ascii_alphabetic() => {
            Some(format!("{}:\\", char::from(*letter).to_ascii_uppercase()))
        }
        _ => None,
    };
    let volume = unverbatim(volume);
    let volume = volume.trim_end_matches('\\');
    if volume.starts_with(r"\\") {
        return letter(&unverbatim(folder)).unwrap_or_else(|| volume.to_owned());
    }
    match letter(volume) {
        Some(root) if volume.len() == 2 => root,
        // A volume that is mounted into a folder.
        _ => volume.to_owned(),
    }
}

#[cfg(unix)]
fn locate(folder: PathBuf) -> Option<DriveSpace> {
    // Without the folder, what is above it may be on another drive.
    let real = std::fs::canonicalize(&folder)
        .ok()
        .filter(|real| real.is_dir())?;
    let mut root = real.as_path();
    while let Some(above) = root.parent().filter(|above| same(above, &real)) {
        root = above;
    }
    let (free, total) = space(root)?;
    Some(DriveSpace {
        root: root.into(),
        name: None,
        free,
        total,
    })
}

/// A line of the table of mounts.
#[cfg(target_os = "linux")]
#[derive(Debug, PartialEq)]
struct Mount {
    source: PathBuf,
    point: PathBuf,
    kind: String,
    read_only: bool,
}

#[cfg(target_os = "linux")]
impl Mount {
    /// Whether it looks like a place the user would keep games on.
    fn is_drive(&self) -> bool {
        let below = ["/mnt", "/media", "/run/media"];
        !self.read_only
            && (self
                .source
                .as_os_str()
                .as_encoded_bytes()
                .starts_with(b"/dev/")
                || ["nfs", "nfs4", "cifs", "smb3"].contains(&self.kind.as_str())
                || (below.iter()).any(|b| self.point != Path::new(b) && self.point.starts_with(b)))
    }
}

/// Reads /proc/self/mounts, where spaces and the like are written as \040.
#[cfg(target_os = "linux")]
fn mounts(table: &[u8]) -> Vec<Mount> {
    use std::{ffi::OsString, os::unix::ffi::OsStringExt};

    fn plain(field: &[u8]) -> PathBuf {
        let mut bytes = Vec::with_capacity(field.len());
        let mut rest = field;
        while let Some((&first, tail)) = rest.split_first() {
            let code = (first == b'\\')
                .then(|| tail.get(..3))
                .flatten()
                .and_then(|digits| std::str::from_utf8(digits).ok())
                .and_then(|digits| u8::from_str_radix(digits, 8).ok());
            bytes.push(code.unwrap_or(first));
            rest = if code.is_some() { &tail[3..] } else { tail };
        }
        OsString::from_vec(bytes).into()
    }

    let lines = table.split(|b| *b == b'\n');
    lines
        .filter_map(|line| {
            let mut fields = line.split(|b| *b == b' ');
            let (source, point) = (fields.next()?, fields.next()?);
            let (kind, options) = (fields.next()?, fields.next()?);
            Some(Mount {
                source: plain(source),
                point: plain(point),
                kind: String::from_utf8_lossy(kind).into_owned(),
                read_only: options.split(|b| *b == b',').any(|o| o == b"ro"),
            })
        })
        .collect()
}

/// A mount, or the home folder, whose drive is listed whatever it is mounted as.
#[cfg(unix)]
struct Candidate {
    root: PathBuf,
    home: Option<PathBuf>,
}

#[cfg(unix)]
struct Found {
    device: u64,
    home: Option<PathBuf>,
    drive: Drive,
}

#[cfg(target_os = "linux")]
fn candidates() -> Vec<Candidate> {
    let table = std::fs::read("/proc/self/mounts").unwrap_or_default();
    let mounts = mounts(&table);
    let home = std::env::home_dir().map(|home| {
        let holding = mounts.iter().filter(|m| home.starts_with(&m.point));
        let root = holding.max_by_key(|m| m.point.as_os_str().len());
        Candidate {
            root: root.map_or_else(|| home.clone(), |m| m.point.clone()),
            home: Some(home),
        }
    });
    let drives = mounts.iter().filter(|m| m.is_drive()).map(|m| Candidate {
        root: m.point.clone(),
        home: None,
    });
    home.into_iter().chain(drives).collect()
}

/// Only the drive of the home folder.
#[cfg(all(unix, not(target_os = "linux")))]
fn candidates() -> Vec<Candidate> {
    let home = std::env::home_dir().map(|home| {
        let mut root = home.as_path();
        while let Some(above) = root.parent().filter(|above| same(above, &home)) {
            root = above;
        }
        Candidate {
            root: root.into(),
            home: Some(home.clone()),
        }
    });
    home.into_iter().collect()
}

#[cfg(unix)]
fn query(candidate: Candidate) -> Option<Found> {
    use std::{fs, os::unix::fs::MetadataExt};

    let Candidate { root, home } = candidate;
    let metadata = fs::metadata(&root).ok()?;
    if !metadata.is_dir() {
        return None;
    }
    let (free, total) = space(&root)?;
    Some(Found {
        device: metadata.dev(),
        home,
        drive: Drive {
            name: None,
            folder: root.join("Archieve"),
            root,
            free,
            total,
        },
    })
}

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
    Some(plain(&volume_root(folder)?.to_string_lossy()))
}

/// The same as Windows writes it.
#[cfg(windows)]
fn volume_root(folder: &Path) -> Option<std::ffi::OsString> {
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
    Some(root)
}

/// The different ways Windows writes the same root, made equal.
#[cfg(any(windows, test))]
fn plain(root: &str) -> String {
    unverbatim(root).trim_end_matches('\\').to_lowercase()
}

/// Without the prefix that Windows puts before long paths.
#[cfg(any(windows, test))]
fn unverbatim(path: &str) -> String {
    match path.strip_prefix(r"\\?\UNC\") {
        Some(share) => format!(r"\\{share}"),
        None => path.strip_prefix(r"\\?\").unwrap_or(path).to_owned(),
    }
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
    fn a_root_is_shown_as_the_user_knows_it() {
        let shown = |folder, volume| shown_root(folder, volume);
        assert_eq!(shown(r"d:\Games", r"\\?\D:\"), r"D:\");
        assert_eq!(shown(r"Z:\Games", r"\\?\UNC\nas\Games\"), r"Z:\");
        assert_eq!(
            shown(r"\\nas\Games\a", r"\\?\UNC\nas\Games\"),
            r"\\nas\Games"
        );
        // A link to another drive, and a volume mounted into a folder.
        assert_eq!(shown(r"C:\Games", r"\\?\E:\"), r"E:\");
        assert_eq!(shown(r"C:\Disk\Games", r"\\?\C:\Disk\"), r"C:\Disk");
    }

    #[test]
    fn the_drive_of_a_folder_is_found() {
        let temp = std::env::temp_dir();
        let drive = of(&temp).unwrap();
        assert!(drive.total >= drive.free);
        assert!(same(&drive.root, &temp));
        assert!(of(&temp.join("archieve-none")).is_none());
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn the_table_of_mounts_is_read() {
        let table = b"/dev/sda2 / ext4 rw,relatime 0 0\n\
            proc /proc proc rw 0 0\n\
            //nas/games /home/me/My\\040Games cifs rw,vers=3.0 0 0\n\
            /dev/sr0 /media/me/disc iso9660 ro,nosuid 0 0\n\
            tank/games /mnt/a\\134b zfs rw 0 0\n\
            tmpfs /mnt tmpfs rw 0 0\n\
            broken\n";
        let mounts = mounts(table);
        let points: Vec<_> = mounts.iter().map(|m| m.point.to_str().unwrap()).collect();
        assert_eq!(
            points,
            [
                "/",
                "/proc",
                "/home/me/My Games",
                "/media/me/disc",
                r"/mnt/a\b",
                "/mnt"
            ]
        );
        assert_eq!(mounts[2].source, Path::new("//nas/games"));
        assert_eq!(mounts[2].kind, "cifs");
        assert!(mounts[3].read_only);
        let drives: Vec<_> = mounts.iter().map(Mount::is_drive).collect();
        assert_eq!(drives, [true, false, true, false, true, false]);
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn the_drive_of_the_home_folder_is_listed() {
        let home = std::env::home_dir().unwrap();
        let drives = list();
        let drive = drives.iter().find(|d| d.folder == home.join("Archieve"));
        let drive = drive.unwrap_or_else(|| panic!("no home in {drives:?}"));
        assert!(same(&drive.root, &home));
        assert!(drive.total > 0 && drive.free <= drive.total);
    }

    #[cfg(windows)]
    #[test]
    fn the_system_drive_is_listed() {
        let system = std::env::var("SystemDrive").unwrap();
        let root = PathBuf::from(format!("{system}\\"));
        let drives = list();
        let drive = drives.iter().find(|d| d.root == root);
        let drive = drive.unwrap_or_else(|| panic!("no {system} in {drives:?}"));
        assert_eq!(drive.folder, root.join("Archieve"));
        assert!(drive.total > 0 && drive.free <= drive.total);
    }

    #[test]
    fn roots_are_compared_however_they_are_written() {
        assert_eq!(plain(r"\\?\C:\"), plain("c:"));
        assert_eq!(plain(r"\\?\UNC\Server\Games\"), plain(r"\\server\games"));
        assert_ne!(plain(r"C:\"), plain(r"D:\"));
    }
}
