//! Updates installed games.
//!
//! An update is loaded into a workshop of its own next to the game, which may be played
//! meanwhile. Then the files are exchanged by renaming only, so that it can be taken back if
//! something is in use, and finished later if the client dies in between.
//!
//! # Manifest
//!
//! `.archieve-files.json` in a game's folder says what Archieve put there. A file that is not
//! as noted was changed by the user or the game, and is never deleted or lost.
//!
//! # Deletion list
//!
//! An incremental package (archive or folder) may hold `.archieve-deleted.txt` in its root:
//! UTF-8 (a BOM is allowed), one file per line, relative to the game's folder, with "/" or
//! "\" between folders, LF or CRLF. Empty lines are skipped. There are no comments, wildcards
//! or folders, as folders vanish once they are empty. A file that the same package brings
//! stays. One invalid line, and nothing is applied. The list never becomes part of the game,
//! and in a complete package it is ignored.

use std::{
    collections::{BTreeSet, HashMap, HashSet},
    fs::{self, File},
    io::{self, Read},
    path::{Path, PathBuf},
    sync::Arc,
    time::UNIX_EPOCH,
};

use serde::{Deserialize, Serialize};
use tokio::sync::watch;

use super::{
    Games, Installed as Game, Job, MARKER, Marker, Saved, StartEntry, Status, WORKSHOP, Wanted,
    blocking, default_program, load::Loaded, moving::MoveStatus, not_written, owner, remove,
    usable,
};
use crate::{
    connection::{Connection, file_name, write_json},
    unpack::{Entry, Kept, STOPPED, inside},
};

const MANIFEST: &str = ".archieve-files.json";
const DELETION_LIST: &str = ".archieve-deleted.txt";
/// In the workshop, says how the files get exchanged.
const APPLY: &str = "apply.json";
/// In a game's folder, where files of the user go that an update replaces.
pub(super) const ASIDE: &str = "Gesicherte Dateien";
const RUNNING: &str = "Das Spiel läuft gerade. Beende es und setze das Update dann fort.";
const CHANGED_MEANWHILE: &str =
    "Eine Datei des Spiels hat sich während des Updates geändert. Setze das Update fort.";

/// A file as Archieve put it into a game.
#[derive(Clone, Serialize, Deserialize)]
pub(super) struct Noted {
    path: String,
    size: u64,
    /// Milliseconds since 1970.
    modified: u64,
    crc: Option<u32>,
    tag: Option<String>,
}

impl Noted {
    fn new(entry: &Entry, path: String, modified: u64) -> Self {
        Self {
            path,
            size: entry.size,
            modified,
            crc: entry.crc,
            tag: entry.tag.clone(),
        }
    }
}

/// The installed game that gets updated.
pub(super) struct Old {
    pub(super) version: Option<String>,
    folder: PathBuf,
    files: Vec<Noted>,
}

/// The installed files by their names in lower case.
pub(super) struct Installed<'a> {
    folder: &'a Path,
    noted: HashMap<String, &'a Noted>,
}

impl Old {
    pub(super) fn installed(&self) -> Installed<'_> {
        let noted = self.files.iter().map(|n| (n.path.to_lowercase(), n));
        Installed {
            folder: &self.folder,
            noted: noted.collect(),
        }
    }
}

impl Installed<'_> {
    /// Where the file of that name is, or would go.
    fn place(&self, path: &str) -> String {
        match self.noted.get(&path.to_lowercase()) {
            Some(noted) if found(self.folder, &noted.path).is_some() => noted.path.clone(),
            _ => resolve(self.folder, path),
        }
    }

    /// The installed file, if it has the content of `entry`.
    pub(super) fn same(&self, entry: &Entry) -> Option<Kept> {
        let place = self.place(&entry.path);
        let found = found(self.folder, &place)?;
        if !found.is_file() || found.len() != entry.size {
            return None;
        }
        let path = inside(self.folder, &place)?;
        let noted = self.noted.get(&entry.path.to_lowercase());
        let as_noted = noted.is_some_and(|noted| {
            (equal(&noted.crc, &entry.crc) || equal(&noted.tag, &entry.tag))
                && is_unchanged(&path, noted)
        });
        // Empty files are all the same, and archives note no checksum for them.
        let same =
            entry.size == 0 || as_noted || entry.crc.is_some_and(|crc| crc_of(&path) == Some(crc));
        same.then(|| Kept {
            size: found.len(),
            modified: modified(&found),
            path,
        })
    }
}

fn equal<T: PartialEq>(a: &Option<T>, b: &Option<T>) -> bool {
    a.is_some() && a == b
}

pub(super) fn same_version(a: &Option<String>, b: &Option<String>) -> bool {
    let lower = |v: &Option<String>| v.as_ref().map(|v| v.to_lowercase());
    lower(a) == lower(b)
}

/// Names in the root of a game that belong to Archieve.
pub(super) fn is_reserved(path: &str) -> bool {
    [MARKER, MANIFEST, DELETION_LIST]
        .iter()
        .any(|name| path.eq_ignore_ascii_case(name))
}

pub(super) fn is_deletion_list(path: &str) -> bool {
    path.eq_ignore_ascii_case(DELETION_LIST)
}

/// The files that a deletion list names, in lower case. None if it is not valid.
pub(super) fn parse_deletions(bytes: &[u8]) -> Option<Vec<String>> {
    let text = std::str::from_utf8(bytes).ok()?;
    let text = text.strip_prefix('\u{feff}').unwrap_or(text);
    text.lines()
        .filter(|line| !line.trim().is_empty())
        .map(|line| {
            if line.ends_with(['/', '\\']) {
                return None;
            }
            let path = inside(Path::new(""), line)?;
            let parts: Option<Vec<&str>> = path.iter().map(|p| p.to_str()).collect();
            Some(parts?.join("/").to_lowercase())
        })
        .collect()
}

/// Removes the files of these names from a game in the workshop, and the folders that this
/// leaves empty.
pub(super) fn remove_files(game: &Path, names: &BTreeSet<String>) -> io::Result<()> {
    let mut found = Vec::new();
    walk(game, "", &mut |path, kind| {
        if !kind.is_dir() && names.contains(&path.to_lowercase()) {
            found.push(path.to_owned());
        }
    })?;
    for path in found {
        if let Some(file) = inside(game, &path) {
            fs::remove_file(file)?;
            prune(game, &path);
        }
    }
    Ok(())
}

/// Everything below the folder, with its path relative to it. Links are not followed.
fn walk(folder: &Path, prefix: &str, see: &mut dyn FnMut(&str, fs::FileType)) -> io::Result<()> {
    for entry in fs::read_dir(folder)? {
        let entry = entry?;
        let path = format!("{prefix}{}", entry.file_name().to_string_lossy());
        let kind = entry.file_type()?;
        see(&path, kind);
        if kind.is_dir() {
            walk(&entry.path(), &format!("{path}/"), see)?;
        }
    }
    Ok(())
}

/// Removes the folders above `path` that are empty, but never `root`.
fn prune(root: &Path, path: &str) {
    let mut path = path;
    while let Some((parent, _)) = path.rsplit_once('/') {
        // Fails if something is in it.
        if !inside(root, parent).is_some_and(|folder| fs::remove_dir(folder).is_ok()) {
            return;
        }
        path = parent;
    }
}

/// The folders above `path`, outermost first.
fn parents(path: &str) -> impl Iterator<Item = &str> {
    path.match_indices('/').map(|(at, _)| &path[..at])
}

/// Whether one of the folders above `path` is something else, such as a file or a link.
fn is_blocked(root: &Path, path: &str) -> bool {
    parents(path).any(|parent| {
        inside(root, parent)
            .and_then(|p| fs::symlink_metadata(p).ok())
            .is_some_and(|found| !found.is_dir())
    })
}

/// What is at `path`, without following any link.
fn found(root: &Path, path: &str) -> Option<fs::Metadata> {
    if is_blocked(root, path) {
        return None;
    }
    fs::symlink_metadata(inside(root, path)?).ok()
}

/// The path as it is on disk, where case may differ.
fn resolve(root: &Path, path: &str) -> String {
    let mut folder = root.to_path_buf();
    let parts: Vec<String> = path
        .split('/')
        .map(|part| {
            let mut name = part.to_owned();
            let is_folder = fs::symlink_metadata(&folder).is_ok_and(|f| f.is_dir());
            if is_folder && fs::symlink_metadata(folder.join(part)).is_err() {
                let wanted = part.to_lowercase();
                let mut entries = fs::read_dir(&folder).into_iter().flatten().flatten();
                let found = entries.find_map(|e| {
                    let found = e.file_name().into_string().ok()?;
                    (found.to_lowercase() == wanted).then_some(found)
                });
                name = found.unwrap_or(name);
            }
            folder.push(&name);
            name
        })
        .collect();
    parts.join("/")
}

fn modified(found: &fs::Metadata) -> u64 {
    let since = found.modified().ok();
    let since = since.and_then(|time| time.duration_since(UNIX_EPOCH).ok());
    since.map_or(0, |since| since.as_millis() as u64)
}

fn crc_of(path: &Path) -> Option<u32> {
    let mut file = File::open(path).ok()?;
    let mut hasher = crc32fast::Hasher::new();
    let mut buffer = vec![0; 64 << 10];
    loop {
        match file.read(&mut buffer).ok()? {
            0 => return Some(hasher.finalize()),
            length => hasher.update(&buffer[..length]),
        }
    }
}

fn same_bytes(a: &Path, b: &Path) -> io::Result<bool> {
    let (mut a, mut b) = (File::open(a)?, File::open(b)?);
    if a.metadata()?.len() != b.metadata()?.len() {
        return Ok(false);
    }
    let (mut left, mut right) = (vec![0; 64 << 10], vec![0; 64 << 10]);
    loop {
        let length = a.read(&mut left)?;
        if length == 0 {
            return Ok(true);
        }
        b.read_exact(&mut right[..length])?;
        if left[..length] != right[..length] {
            return Ok(false);
        }
    }
}

/// Whether the file is still as it was put there.
fn is_unchanged(path: &Path, noted: &Noted) -> bool {
    let Ok(found) = fs::symlink_metadata(path) else {
        return false;
    };
    // Some file systems only keep even seconds.
    found.is_file()
        && found.len() == noted.size
        && (modified(&found).abs_diff(noted.modified) <= 2000
            || noted.crc.is_some_and(|crc| crc_of(path) == Some(crc)))
}

/// Writes the manifest of a game that is still in the workshop.
pub(super) fn note_installed(game: &Path, files: &[Entry]) -> io::Result<()> {
    let files: Vec<Noted> = files
        .iter()
        .map(|entry| {
            let found = inside(game, &entry.path).and_then(|p| fs::symlink_metadata(p).ok());
            Noted::new(
                entry,
                entry.path.clone(),
                found.as_ref().map_or(0, modified),
            )
        })
        .collect();
    write_manifest(game, &files)
}

fn write_manifest(folder: &Path, files: &[Noted]) -> io::Result<()> {
    let path = folder.join(MANIFEST);
    // The archive may bring its own folder of that name.
    if fs::symlink_metadata(&path).is_ok_and(|found| found.is_dir()) {
        remove(&path)?;
    }
    write_json(&path, &files)
}

/// Games that were installed without one have no file that counts as unchanged.
fn read_manifest(folder: &Path) -> Vec<Noted> {
    let bytes = fs::read(folder.join(MANIFEST)).unwrap_or_default();
    let files: Vec<Noted> = serde_json::from_slice(&bytes).unwrap_or_default();
    // The user may have changed it.
    let valid =
        |n: &Noted| inside(folder, &n.path).is_some() && !is_reserved(&n.path.replace('\\', "/"));
    files.into_iter().filter(valid).collect()
}

/// How the files of a game get exchanged. All paths are relative, with "/".
#[derive(Serialize, Deserialize)]
struct Apply {
    version: Option<String>,
    /// None if the server did not tell.
    #[serde(default)]
    entries: Option<Vec<StartEntry>>,
    delete: Vec<String>,
    /// What is in the way of a file or folder of the new version.
    blockers: Vec<Blocker>,
    place: Vec<Place>,
    /// Empty folders of the new version.
    folders: Vec<String>,
    /// Folders that are not there yet, outermost first.
    created: Vec<String>,
    /// The new manifest.
    files: Vec<Noted>,
    /// Where files of the user go, relative to the game's folder.
    aside: String,
    /// Every new file is in its place. Only `complete` is left, and nothing is taken back.
    #[serde(default)]
    exchanged: bool,
}

#[derive(Serialize, Deserialize)]
struct Blocker {
    path: String,
    is_folder: bool,
}

#[derive(Serialize, Deserialize)]
struct Place {
    /// Where the new file waits in the workshop.
    staged: String,
    path: String,
    /// Whether there is a file to move away, and whether that one is the user's.
    replaces: Option<bool>,
}

/// The folders of one exchange.
struct Places {
    folder: PathBuf,
    /// The new files.
    staged: PathBuf,
    /// Files that are replaced or deleted and were not changed.
    old: PathBuf,
    /// Files of the user that are to be kept.
    mine: PathBuf,
}

impl Places {
    fn new(folder: &Path, workshop: &Path) -> Self {
        Self {
            folder: folder.to_path_buf(),
            staged: workshop.join("game"),
            old: workshop.join("old"),
            mine: workshop.join("mine"),
        }
    }

    fn aside_of(&self, is_mine: bool) -> &Path {
        match is_mine {
            true => &self.mine,
            false => &self.old,
        }
    }
}

/// Compares the installed game with what was loaded. Changes nothing.
fn plan(old: &Old, loaded: &Loaded, staged: &Path) -> Result<Apply, String> {
    let installed = old.installed();
    let folder = old.folder.as_path();
    let not_read = |e: io::Error| not_written(&e);
    let (mut delete, mut place, mut files) = (Vec::new(), Vec::new(), Vec::new());
    let mut gone = HashSet::new();
    let mut updated = HashSet::new();
    for entry in &loaded.files {
        let lower = entry.path.to_lowercase();
        updated.insert(lower.clone());
        let path = installed.place(&entry.path);
        let target = inside(folder, &path).ok_or("Der Server nennt ungültige Dateinamen.")?;
        let there = found(folder, &path).filter(|f| !f.is_dir());
        let noted = installed.noted.get(&lower).copied();
        let unchanged = there.is_some() && noted.is_some_and(|noted| is_unchanged(&target, noted));
        // Whether the update leaves this file as it was.
        let same_as_before = |crc: Option<u32>| {
            noted.filter(|noted| {
                noted.size == entry.size
                    && (equal(&noted.crc, &crc) || equal(&noted.tag, &entry.tag))
            })
        };
        if let Some(kept) = &entry.kept {
            let as_compared = there.as_ref().filter(|f| {
                f.is_file()
                    && kept.path == target
                    && f.len() == kept.size
                    && modified(f) == kept.modified
            });
            match (as_compared, same_as_before(entry.crc)) {
                (Some(found), _) => files.push(Noted::new(entry, path, modified(found))),
                (None, Some(noted)) if there.is_some() => files.push(noted.clone()),
                _ => return Err(CHANGED_MEANWHILE.into()),
            }
            continue;
        }
        let waiting =
            inside(staged, &entry.path).ok_or("Der Server nennt ungültige Dateinamen.")?;
        let replaces = match &there {
            None => None,
            Some(_) if unchanged => Some(false),
            Some(found) => {
                if found.is_file() && same_bytes(&waiting, &target).map_err(not_read)? {
                    files.push(Noted::new(entry, path, modified(found)));
                    continue;
                }
                let crc = entry.crc.or_else(|| {
                    noted.and_then(|n| n.crc)?;
                    crc_of(&waiting)
                });
                if let Some(noted) = same_as_before(crc) {
                    files.push(noted.clone());
                    continue;
                }
                Some(true)
            }
        };
        // The time is taken once the file is there.
        files.push(Noted::new(entry, path.clone(), 0));
        place.push(Place {
            staged: entry.path.clone(),
            path,
            replaces,
        });
    }

    // Deletions. Only what is unchanged goes.
    let mut candidates: Vec<&String> = match loaded.complete {
        true => installed.noted.keys().collect(),
        false => loaded.removed.iter().collect(),
    };
    candidates.sort();
    for lower in candidates {
        let Some(noted) = installed
            .noted
            .get(lower)
            .filter(|_| !updated.contains(lower))
        else {
            continue;
        };
        let target = inside(folder, &noted.path);
        if found(folder, &noted.path).is_none() {
            gone.insert(lower.clone());
        } else if target.is_some_and(|target| is_unchanged(&target, noted)) {
            gone.insert(lower.clone());
            delete.push(noted.path.clone());
        }
    }

    let mut folders = Vec::new();
    walk(staged, "", &mut |path, kind| {
        let empty = inside(staged, path)
            .is_some_and(|p| fs::read_dir(p).is_ok_and(|mut entries| entries.next().is_none()));
        if kind.is_dir() && empty {
            folders.push(resolve(folder, path));
        }
    })
    .map_err(not_read)?;

    let mut blockers: Vec<Blocker> = Vec::new();
    let mut created = BTreeSet::new();
    let targets = place.iter().map(|p| (p.path.as_str(), false));
    let targets = targets.chain(folders.iter().map(|f| (f.as_str(), true)));
    for (path, is_folder) in targets {
        let own = is_folder.then_some(path);
        for parent in parents(path).chain(own) {
            match found(folder, parent) {
                Some(found) if found.is_dir() => {}
                other => {
                    // Moving it away would take with it all that the update does not bring.
                    if !loaded.complete && other.as_ref().is_some_and(fs::Metadata::is_symlink) {
                        return Err(format!(
                            "Im Ordner des Spiels ist „{parent}“ eine Verknüpfung. Darin kann Archieve nichts aktualisieren."
                        ));
                    }
                    created.insert(parent.to_owned());
                    if other.is_some() && !blockers.iter().any(|b| b.path == parent) {
                        blockers.push(Blocker {
                            path: parent.to_owned(),
                            is_folder: false,
                        });
                    }
                }
            }
        }
        if !is_folder && found(folder, path).is_some_and(|f| f.is_dir()) {
            blockers.push(Blocker {
                path: path.to_owned(),
                is_folder: true,
            });
        }
    }

    // Old entries stay, unless their file is deleted, replaced or moved out of the way.
    let moved = |path: &str| {
        blockers
            .iter()
            .any(|b| b.path == path || parents(path).any(|p| p == b.path))
    };
    let earlier = old.files.iter().filter(|noted| {
        let lower = noted.path.to_lowercase();
        !updated.contains(&lower) && !gone.contains(&lower) && !moved(&noted.path)
    });
    files.extend(earlier.cloned());

    let name = old.version.as_deref().map(file_name).unwrap_or_default();
    let name = match name.as_str() {
        "" => "ohne Nummer",
        name => name,
    };
    let numbered = |name: &str, count: u32| match count {
        1 => name.to_owned(),
        _ => format!("{name} ({count})"),
    };
    let base = (1..)
        .map(|count| numbered(ASIDE, count))
        .find(|base| fs::symlink_metadata(folder.join(base)).map_or(true, |f| f.is_dir()))
        .expect("there is always a free name");
    let aside = (1..)
        .map(|count| format!("{base}/{}", numbered(name, count)))
        .find(|path| fs::symlink_metadata(folder.join(path)).is_err())
        .expect("there is always a free name");

    Ok(Apply {
        version: loaded.version.clone(),
        entries: loaded.entries.clone(),
        delete,
        blockers,
        place,
        folders,
        created: created.into_iter().collect(),
        files,
        aside,
        exchanged: false,
    })
}

/// Fails if Windows has one of the files open, which would stop the exchange halfway.
#[cfg(windows)]
fn check_unused(apply: &Apply, folder: &Path, game: &Game) -> Result<(), String> {
    // ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION.
    const IN_USE: [i32; 2] = [32, 33];
    let replaced = apply.place.iter().filter(|p| p.replaces.is_some());
    let programs = apply.files.iter().map(|f| f.path.as_str()).filter(|path| {
        Path::new(path)
            .extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("exe"))
    });
    let mut paths = replaced
        .map(|p| p.path.as_str())
        .chain(apply.delete.iter().map(String::as_str))
        .chain(programs)
        .chain(game.program.as_deref())
        .chain(game.entries.iter().map(|e| e.path.as_str()));
    let used = paths.any(|path| {
        found(folder, path).is_some_and(|f| f.is_file())
            && inside(folder, path).is_some_and(|path| {
                let opened = File::options().write(true).open(path);
                opened.is_err_and(|e| e.raw_os_error().is_some_and(|c| IN_USE.contains(&c)))
            })
    });
    match used {
        true => Err(RUNNING.into()),
        false => Ok(()),
    }
}

#[cfg(not(windows))]
fn check_unused(_: &Apply, _: &Path, _: &Game) -> Result<(), String> {
    Ok(())
}

fn exists(path: &Path) -> bool {
    fs::symlink_metadata(path).is_ok()
}

/// Renames, and on Windows waits a while for a virus scanner to let go. `patience` is shared
/// by all files of one exchange.
pub(super) fn rename(from: &Path, to: &Path, patience: &mut u32) -> io::Result<()> {
    if let Some(parent) = to.parent() {
        fs::create_dir_all(parent)?;
    }
    loop {
        match fs::rename(from, to) {
            Err(_) if cfg!(windows) && *patience > 0 => {
                *patience -= 1;
                std::thread::sleep(std::time::Duration::from_millis(500));
            }
            result => return result,
        }
    }
}

const PATIENCE: u32 = 20;

/// One step of the exchange. Whether it is done already shows on the disk, so that it can be
/// repeated after a crash.
enum Step<'a> {
    /// From the game into the workshop.
    Away {
        path: &'a str,
        to: &'a Path,
        is_folder: bool,
        /// The new file for this place. Once it is gone from the workshop, what is here is
        /// the new one, and stays.
        before: Option<&'a str>,
    },
    Prune(&'a str),
    /// From the workshop into the game.
    Put(&'a Place),
    Folder(&'a str),
}

fn steps<'a>(apply: &'a Apply, places: &'a Places) -> Vec<Step<'a>> {
    let mut steps = Vec::new();
    for path in &apply.delete {
        steps.push(Step::Away {
            path,
            to: &places.old,
            is_folder: false,
            before: None,
        });
    }
    steps.extend(apply.delete.iter().map(|path| Step::Prune(path)));
    for blocker in &apply.blockers {
        steps.push(Step::Away {
            path: &blocker.path,
            to: &places.mine,
            is_folder: blocker.is_folder,
            before: None,
        });
    }
    for place in &apply.place {
        if let Some(is_mine) = place.replaces {
            steps.push(Step::Away {
                path: &place.path,
                to: places.aside_of(is_mine),
                is_folder: false,
                before: Some(&place.staged),
            });
        }
        steps.push(Step::Put(place));
    }
    steps.extend(apply.folders.iter().map(|path| Step::Folder(path)));
    steps
}

impl Step<'_> {
    fn run(&self, places: &Places, patience: &mut u32) -> io::Result<()> {
        let folder = &places.folder;
        let at = |root: &Path, path: &str| {
            inside(root, path).ok_or_else(|| io::Error::from(io::ErrorKind::InvalidInput))
        };
        match *self {
            Step::Away {
                path,
                to,
                is_folder,
                before,
            } => {
                if let Some(staged) = before
                    && !exists(&at(&places.staged, staged)?)
                {
                    return Ok(());
                }
                let to = at(to, path)?;
                // The kind tells it apart from what the update has put there since.
                if !exists(&to) && found(folder, path).is_some_and(|f| f.is_dir() == is_folder) {
                    rename(&at(folder, path)?, &to, patience)?;
                }
            }
            Step::Prune(path) => prune(folder, path),
            Step::Put(place) => {
                let from = at(&places.staged, &place.staged)?;
                let to = at(folder, &place.path)?;
                let there = found(folder, &place.path);
                if exists(&from) {
                    if there.is_some() || is_blocked(folder, &place.path) {
                        return Err(io::Error::other(format!("„{}“ ist im Weg", place.path)));
                    }
                    rename(&from, &to, patience)?;
                    return Ok(());
                }
                // If there was a file before, it has to have made way, or this is still it.
                let made_way = match place.replaces {
                    Some(is_mine) => exists(&at(places.aside_of(is_mine), &place.path)?),
                    None => true,
                };
                if !made_way || !there.is_some_and(|f| !f.is_dir()) {
                    return Err(io::Error::other(format!("„{}“ fehlt", place.path)));
                }
            }
            Step::Folder(path) => {
                if !is_blocked(folder, path) {
                    fs::create_dir_all(at(folder, path)?)?;
                }
            }
        }
        Ok(())
    }
}

/// Takes the exchange back, as far as the disk shows that it was done.
fn roll_back(apply: &Apply, places: &Places) -> io::Result<()> {
    let folder = &places.folder;
    let mut patience = PATIENCE;
    let mut result = Ok(());
    // Back from the workshop, where only this update puts anything.
    let back = |root: &Path, path: &str, patience: &mut u32| -> io::Result<()> {
        let (Some(from), Some(to)) = (inside(root, path), inside(folder, path)) else {
            return Ok(());
        };
        if !exists(&from) {
            return Ok(());
        }
        // A folder that the update made in its place.
        let _ = fs::remove_dir(&to);
        if exists(&to) {
            return Err(io::Error::other(format!("„{path}“ ist im Weg")));
        }
        rename(&from, &to, patience)
    };
    for place in apply.place.iter().rev() {
        let (Some(staged), Some(target)) = (
            inside(&places.staged, &place.staged),
            inside(folder, &place.path),
        ) else {
            continue;
        };
        let replaced = place.replaces.map(|is_mine| places.aside_of(is_mine));
        // While the old file is still there, the one in the game is not the new one.
        let moved_away =
            replaced.is_none_or(|r| inside(r, &place.path).is_some_and(|p| exists(&p)));
        if moved_away && !exists(&staged) && found(folder, &place.path).is_some_and(|f| !f.is_dir())
        {
            result = result.and(rename(&target, &staged, &mut patience));
        }
        if let Some(root) = replaced {
            result = result.and(back(root, &place.path, &mut patience));
        }
    }
    for path in apply.created.iter().rev() {
        if let Some(path) = inside(folder, path) {
            // Only if it is empty.
            let _ = fs::remove_dir(path);
        }
    }
    for blocker in apply.blockers.iter().rev() {
        result = result.and(back(&places.mine, &blocker.path, &mut patience));
    }
    for path in apply.delete.iter().rev() {
        result = result.and(back(&places.old, path, &mut patience));
    }
    result
}

/// In tests, stops the exchange at one of its points, as if the client had died there.
pub(super) struct Crash {
    #[cfg(test)]
    pub(super) after: Option<usize>,
}

impl Crash {
    pub(super) fn point(&mut self) -> io::Result<()> {
        #[cfg(test)]
        match &mut self.after {
            Some(0) => return Err(io::Error::other("abgestürzt")),
            Some(after) => *after -= 1,
            None => {}
        }
        Ok(())
    }
}

/// Moves the user's files where they can find them, and notes what is installed now.
fn complete(apply: &mut Apply, places: &Places, id: &str, crash: &mut Crash) -> io::Result<()> {
    let folder = &places.folder;
    let mut mine = Vec::new();
    if places.mine.is_dir() {
        walk(&places.mine, "", &mut |path, kind| {
            if !kind.is_dir() {
                mine.push(path.to_owned());
            }
        })?;
    }
    let mut patience = PATIENCE;
    for path in mine {
        let target = format!("{}/{path}", apply.aside);
        let (Some(from), Some(to)) = (inside(&places.mine, &path), inside(folder, &target)) else {
            return Err(io::Error::other(format!(
                "„{path}“ lässt sich nicht sichern"
            )));
        };
        if is_blocked(folder, &target) || exists(&to) {
            return Err(io::Error::other(format!("„{target}“ ist im Weg")));
        }
        crash.point()?;
        rename(&from, &to, &mut patience)?;
    }
    let placed: HashSet<&str> = apply.place.iter().map(|p| p.path.as_str()).collect();
    for noted in &mut apply.files {
        if placed.contains(noted.path.as_str()) {
            noted.modified = found(folder, &noted.path).as_ref().map_or(0, modified);
        }
    }
    crash.point()?;
    write_manifest(folder, &apply.files)?;
    crash.point()?;
    write_json(&folder.join(MARKER), &Marker { id: id.into() })
}

/// Makes sure that the file is on the drive before anything depends on it.
pub(super) fn sync(file: &Path) {
    // Some drives cannot do this, and then there is nothing better to do.
    let _ = File::options()
        .write(true)
        .open(file)
        .and_then(|f| f.sync_all());
}

/// Where an update of the game in `folder` waits.
pub(super) fn workshop_of(folder: &Path, id: &str) -> Option<PathBuf> {
    let parent = folder.parent()?;
    Some(parent.join(WORKSHOP).join(format!("{id}-update")))
}

/// After a restart, drops updates of games that are gone, and brings back one that has begun
/// but is not noted, so that it can be finished.
pub(super) fn restore(saved: &mut Saved) {
    let games = &saved.games;
    saved
        .pending
        .retain(|w| !w.update || games.iter().any(|g| g.id == w.id));
    for game in games.iter().filter(|g| g.unfinished) {
        if !saved.pending.iter().any(|w| w.id == game.id)
            && let Some(parent) = game.folder.parent()
        {
            saved.pending.push(Wanted {
                id: game.id.clone(),
                title: game.title.clone(),
                version: None,
                folder: parent.to_path_buf(),
                update: true,
                shortcuts: Default::default(),
            });
        }
    }
}

/// Marks a game whose files are being changed, until it is dropped.
pub(super) struct Changing<'a>(&'a Games, String);

impl Drop for Changing<'_> {
    fn drop(&mut self) {
        self.0.busy.lock().unwrap().changing.remove(&self.1);
    }
}

impl Games {
    /// Notes that an update is wanted. `install` then does the work.
    pub fn prepare_update(&self, id: &str, version: Option<String>) -> Result<(), String> {
        self.game(id)?;
        let (title, folder) = {
            let mut jobs = self.jobs.lock().unwrap();
            if jobs.get(id).is_some_and(|j| j.status != Status::Failed) {
                return Err("Dieses Spiel wird schon aktualisiert.".into());
            }
            if self.is_moving(id) {
                return Err("Dieses Spiel wird gerade verschoben.".into());
            }
            if self.busy.lock().unwrap().changing.contains(id) {
                return Err("Dieses Spiel wird gerade gelöscht.".into());
            }
            // Read only now, as a move may just have changed its folder.
            let game = self.game(id)?;
            let folder = game
                .folder
                .parent()
                .ok_or("Dieses Spiel ist nicht installiert.")?;
            jobs.insert(id.into(), Job::new());
            (game.title.clone(), folder.to_path_buf())
        };
        let noted = self.change(|saved| {
            saved.pending.retain(|w| w.id != id);
            saved.pending.push(Wanted {
                id: id.into(),
                title,
                version,
                folder,
                update: true,
                shortcuts: Default::default(),
            });
        });
        if noted.is_err() {
            self.jobs.lock().unwrap().remove(id);
        }
        noted
    }

    pub(super) fn is_unfinished(&self, id: &str) -> bool {
        self.current()
            .games
            .iter()
            .any(|g| g.id == id && g.unfinished)
    }

    /// Fails if the game cannot be removed now.
    pub(super) fn begin_removal(&self, id: &str) -> Result<Changing<'_>, String> {
        const UPDATING: &str = "Das Spiel wird gerade aktualisiert. Brich das zuerst ab.";
        // Held until the game is marked, so that no update begins in between.
        let jobs = self.jobs.lock().unwrap();
        if jobs.get(id).is_some_and(|j| j.status != Status::Failed) {
            return Err(UPDATING.into());
        }
        let mut moves = self.moves.lock().unwrap();
        if moves
            .iter()
            .any(|m| m.id == id && m.status == MoveStatus::Moving)
        {
            return Err("Das Spiel wird gerade verschoben. Brich das zuerst ab.".into());
        }
        let changing = self.mark(id, "Das Spiel läuft noch. Beende es zuerst.", UPDATING)?;
        // A move that still waits goes with the game.
        moves.retain(|m| m.id != id);
        Ok(changing)
    }

    pub(super) fn mark(
        &self,
        id: &str,
        running: &str,
        changing: &str,
    ) -> Result<Changing<'_>, String> {
        let mut busy = self.busy.lock().unwrap();
        if busy.running.iter().any(|r| r == id) {
            return Err(running.into());
        }
        if !busy.changing.insert(id.into()) {
            return Err(changing.into());
        }
        Ok(Changing(self, id.into()))
    }

    pub(super) async fn update_game(
        &self,
        connection: &Connection,
        wanted: &Wanted,
        stop: &mut watch::Receiver<bool>,
    ) -> Result<(), String> {
        let id = wanted.id.as_str();
        let game = self.game(id)?;
        let workshop = wanted.workshop();
        check_folder(&game.folder, id)?;
        if game.unfinished {
            // Without the server, as everything is here.
            let apply = fs::read(workshop.join(APPLY))
                .ok()
                .and_then(|bytes| serde_json::from_slice::<Apply>(&bytes).ok())
                .ok_or("Das letzte Update lässt sich nicht fortsetzen, weil die Notizen dazu fehlen. Es wurde nichts gelöscht.")?;
            let _changing = self.begin_applying(id)?;
            // Better to wait than to take back what is done because a file is open.
            check_unused(&apply, &game.folder, &game)?;
            return self.exchange(id, &game.folder, &workshop, apply).await;
        }

        let folder = game.folder.clone();
        let old = blocking(move || {
            Ok(Old {
                version: game.version,
                files: read_manifest(&folder),
                folder,
            })
        })
        .await
        .map_err(|e| not_written(&e))?;
        let old = Arc::new(old);
        let staged = workshop.join("game");
        let loading = self.load_game(
            connection,
            wanted,
            &workshop,
            &staged,
            stop.clone(),
            Some(old.clone()),
        );
        let Some(loaded) = loading.await? else {
            // Up to date already.
            let _ = blocking(move || remove(&workshop)).await;
            return self.change(|saved| saved.pending.retain(|w| w.id != id));
        };

        let _changing = self.begin_applying(id)?;
        check_folder(&old.folder, id)?;
        let installed = self.game(id)?;
        let (folder, workshop_) = (old.folder.clone(), workshop.clone());
        let apply = tokio::task::spawn_blocking(move || {
            let places = Places::new(&old.folder, &workshop_);
            // Left by an attempt that was taken back. It would count as done.
            for left in [&places.old, &places.mine] {
                if left.exists() {
                    remove(left).map_err(|e| not_written(&e))?;
                }
            }
            let apply = plan(&old, &loaded, &places.staged)?;
            check_unused(&apply, &old.folder, &installed)?;
            let file = workshop_.join(APPLY);
            write_json(&file, &apply).map_err(|e| not_written(&e))?;
            sync(&file);
            Ok::<_, String>(apply)
        })
        .await
        .map_err(|e| not_written(&io::Error::other(e)))??;
        if let Err(error) = self.set_unfinished(id, true) {
            let _ = self.set_unfinished(id, false);
            return Err(error);
        }
        self.exchange(id, &folder, &workshop, apply).await
    }

    /// From now on, cancelling is ignored and the game cannot be started.
    fn begin_applying(&self, id: &str) -> Result<Changing<'_>, String> {
        {
            let mut jobs = self.jobs.lock().unwrap();
            if let Some(job) = jobs.get_mut(id) {
                if *job.stop.borrow() {
                    return Err(STOPPED.into());
                }
                job.status = Status::Applying;
            }
        }
        (self.changed)();
        self.mark(id, RUNNING, "Das Spiel wird gerade gelöscht.")
    }

    fn set_unfinished(&self, id: &str, unfinished: bool) -> Result<(), String> {
        self.change(|saved| {
            for game in saved.games.iter_mut().filter(|g| g.id == id) {
                game.unfinished = unfinished;
            }
        })?;
        sync(&self.file);
        Ok(())
    }

    /// Exchanges the files as `apply` says, and notes the new version.
    async fn exchange(
        &self,
        id: &str,
        folder: &Path,
        workshop: &Path,
        mut apply: Apply,
    ) -> Result<(), String> {
        let places = Places::new(folder, workshop);
        let note = workshop.join(APPLY);
        let (game_id, note_) = (id.to_owned(), note.clone());
        let mut crash = Crash {
            #[cfg(test)]
            after: self.crash_after,
        };
        let done = tokio::task::spawn_blocking(move || {
            let mut patience = PATIENCE;
            let died = |e: io::Error| Failure::Begun(e.to_string());
            let left = match apply.exchanged {
                true => Vec::new(),
                false => steps(&apply, &places),
            };
            for step in left {
                crash.point().map_err(died)?;
                if let Err(error) = step.run(&places, &mut patience) {
                    return Err(match roll_back(&apply, &places) {
                        Ok(()) => Failure::TakenBack(format!(
                            "Das Update ließ sich nicht einspielen: {error}. Das Spiel ist wie vorher."
                        )),
                        Err(_) => Failure::Begun(format!(
                            "Das Update ließ sich nicht einspielen: {error}. Setze es noch einmal fort."
                        )),
                    });
                }
            }
            crash.point().map_err(died)?;
            // From here on nothing is taken back. That has to be noted first, as `complete`
            // moves away what shows how far the exchange got.
            if !apply.exchanged {
                apply.exchanged = true;
                write_json(&note_, &apply).map_err(died)?;
                sync(&note_);
            }
            complete(&mut apply, &places, &game_id, &mut crash).map_err(|e| {
                Failure::Begun(format!(
                    "Das Update ist fast fertig, aber: {e}. Setze es noch einmal fort."
                ))
            })?;
            // Before games.json is saved.
            crash.point().map_err(died)?;
            Ok((apply, places.folder))
        })
        .await
        .unwrap_or_else(|e| Err(Failure::Begun(e.to_string())));
        let (mut apply, folder) = match done {
            Ok(done) => done,
            Err(Failure::Begun(error)) => return Err(error),
            Err(Failure::TakenBack(error)) => {
                self.set_unfinished(id, false)?;
                let _ = fs::remove_file(note);
                return Err(error);
            }
        };

        let game = self.game(id)?;
        let root = folder.clone();
        let named = apply.entries.take();
        let (entries, program, by_hand) = blocking(move || {
            // What is known stays if the server did not tell.
            let entries = usable(&root, named.unwrap_or(game.entries));
            let (program, by_hand) =
                default_program(&root, &game.title, game.program, game.by_hand, &entries);
            Ok((entries, program, by_hand))
        })
        .await
        .map_err(|e| not_written(&e))?;
        let aside = folder.join(&apply.aside);
        let aside = aside.is_dir().then(|| {
            let aside = inside(&folder, &apply.aside).unwrap_or(aside);
            aside.to_string_lossy().into_owned()
        });
        let mut pending = None;
        let saved = self.change(|saved| {
            pending = saved.pending.iter().find(|w| w.id == id).cloned();
            saved.pending.retain(|w| w.id != id);
            for game in saved.games.iter_mut().filter(|g| g.id == id) {
                game.version = apply.version.clone();
                game.program = program.clone();
                game.entries = entries.clone();
                game.by_hand = by_hand;
                game.aside = aside.clone();
                game.unfinished = false;
            }
        });
        if let Err(error) = saved {
            // On disk it is still unfinished, so it has to be here as well.
            let _ = self.change(|saved| {
                saved.pending.extend(pending);
                for game in saved.games.iter_mut().filter(|g| g.id == id) {
                    game.unfinished = true;
                }
            });
            return Err(error);
        }
        let workshop = workshop.to_path_buf();
        let _ = blocking(move || remove(&workshop)).await;
        self.take_icon(id, &folder, program.as_deref());
        Ok(())
    }
}

enum Failure {
    /// The game is as it was before.
    TakenBack(String),
    /// Files are half exchanged.
    Begun(String),
}

/// Nothing is touched unless it is the folder Archieve made for this game.
pub(super) fn check_folder(folder: &Path, id: &str) -> Result<(), String> {
    let shown = folder.display();
    match fs::symlink_metadata(folder) {
        Err(_) => Err(format!(
            "„{shown}“ gibt es nicht mehr. Ist das Laufwerk verbunden?"
        )),
        Ok(found) if !found.is_dir() || owner(folder).as_deref() != Some(id) => Err(format!(
            "Der Ordner „{shown}“ ist nicht der, den Archieve angelegt hat. Es wurde nichts geändert."
        )),
        Ok(_) => Ok(()),
    }
}

#[cfg(test)]
#[path = "update_tests.rs"]
mod tests;
