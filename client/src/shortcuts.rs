//! Shortcuts on the desktop and in the start menu, which open "archieve://start/<id>".
//!
//! Nothing is noted about them: a file with our link in it is ours, whatever it is called now.

use std::{
    fs,
    io::{self, Read, Write},
    path::{Path, PathBuf},
    sync::{Mutex, MutexGuard},
};

use serde::{Deserialize, Serialize};

use crate::{connection::file_name, games::valid_id};

const PREFIX: &str = "archieve://start/";
const LONGEST_ID: usize = 64;
const ENDING: &str = if cfg!(windows) { "url" } else { "desktop" };
/// No shortcut of ours is larger.
const LARGEST: u64 = 64 << 10;

const NOT_CREATED: &str =
    "Die Verknüpfung lässt sich nicht anlegen. Bitte versuche es noch einmal.";
const NOT_DELETED: &str =
    "Die Verknüpfung lässt sich nicht löschen. Bitte versuche es noch einmal.";

#[cfg(windows)]
const OWN_ICON: &[u8] = include_bytes!("../icons/icon.ico");
#[cfg(not(windows))]
const OWN_ICON: &[u8] = include_bytes!("../icons/128x128@2x.png");

/// Where a game has, or should have, a shortcut.
#[derive(Clone, Copy, Default, PartialEq, Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Places {
    pub desktop: bool,
    pub menu: bool,
}

pub struct Shortcuts {
    desktop: Option<PathBuf>,
    menu: Option<PathBuf>,
    /// Of our own, so that the icons survive a move of the game.
    icons: PathBuf,
    lock: Mutex<()>,
}

/// The address that starts the game.
pub fn link(id: &str) -> String {
    format!("{PREFIX}{id}")
}

/// The id in a link. Any web page can open one, so nothing but exactly this form counts.
pub fn parse_link(text: &str) -> Option<String> {
    let head = text.get(..PREFIX.len())?;
    if !head.eq_ignore_ascii_case(PREFIX) {
        return None;
    }
    let rest = &text[PREFIX.len()..];
    let id = rest.strip_suffix('/').unwrap_or(rest);
    usable(id).then(|| id.to_owned())
}

/// The first link among the arguments of a start.
pub fn link_in(mut arguments: impl Iterator<Item = impl AsRef<str>>) -> Option<String> {
    arguments.find_map(|argument| parse_link(argument.as_ref()))
}

fn usable(id: &str) -> bool {
    id.len() <= LONGEST_ID && valid_id(id)
}

impl Shortcuts {
    pub fn new(desktop: Option<PathBuf>, menu: Option<PathBuf>, icons: PathBuf) -> Self {
        // macOS has no such files.
        let supported = !cfg!(target_os = "macos");
        Self {
            desktop: desktop.filter(|_| supported),
            menu: menu.filter(|_| supported),
            icons,
            lock: Mutex::default(),
        }
    }

    /// To be held by whoever creates or deletes, so that nothing is created twice.
    pub fn alone(&self) -> MutexGuard<'_, ()> {
        self.lock.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn places(&self, id: &str) -> Places {
        let there = |folder: &Option<PathBuf>| {
            folder
                .as_ref()
                .is_some_and(|folder| !ours(folder, id).is_empty())
        };
        Places {
            desktop: there(&self.desktop),
            menu: there(&self.menu),
        }
    }

    /// Creates the missing shortcuts and deletes the ones that are not wanted. No file is
    /// ever overwritten.
    pub fn set(
        &self,
        id: &str,
        title: &str,
        places: Places,
        picture: Option<&[u8]>,
    ) -> Result<(), String> {
        if !usable(id) {
            return Err(NOT_CREATED.into());
        }
        let mut result = Ok(());
        for (folder, wanted, is_menu) in [
            (&self.desktop, places.desktop, false),
            (&self.menu, places.menu, true),
        ] {
            let Some(folder) = folder else { continue };
            let there = ours(folder, id);
            let done = if !wanted {
                let done = delete(&there);
                if is_menu {
                    remove_menu_folder(folder);
                }
                done
            } else if there.is_empty() {
                self.create(folder, is_menu, id, title, picture)
                    .map_err(|_| NOT_CREATED.to_string())
            } else {
                Ok(())
            };
            result = result.and(done);
        }
        if self.places(id) == Places::default() {
            let _ = fs::remove_file(self.icon_file(id));
        }
        result
    }

    /// Deletes everything of the game.
    pub fn remove(&self, id: &str) {
        // Nothing is created, so neither title nor picture matter.
        let _ = self.set(id, "", Places::default(), None);
    }

    /// Puts the new picture into the icon, if the game has one.
    pub fn refresh_icon(&self, id: &str, picture: Option<&[u8]>) {
        if !usable(id) {
            return;
        }
        let (path, bytes) = (self.icon_file(id), icon_of(picture));
        if fs::read(&path).is_ok_and(|old| old != bytes) {
            // Without "create", so that an icon that is just being removed stays away.
            let written = fs::OpenOptions::new()
                .write(true)
                .truncate(true)
                .open(&path)
                .and_then(|mut file| file.write_all(bytes));
            if written.is_ok() {
                icons_changed();
            }
        }
    }

    fn icon_file(&self, id: &str) -> PathBuf {
        let ending = if cfg!(windows) { "ico" } else { "png" };
        self.icons.join(format!("{id}.{ending}"))
    }

    fn create(
        &self,
        folder: &Path,
        is_menu: bool,
        id: &str,
        title: &str,
        picture: Option<&[u8]>,
    ) -> io::Result<()> {
        let (icon, bytes) = (self.icon_file(id), icon_of(picture));
        if !fs::read(&icon).is_ok_and(|old| old == bytes) {
            fs::create_dir_all(&self.icons)?;
            fs::write(&icon, bytes)?;
            icons_changed();
        }
        let content = content(id, title, &icon)?;
        // The desktop is the system's business.
        if is_menu {
            fs::create_dir_all(folder)?;
        }
        let name = base_name(title);
        for count in 1..1000 {
            let path = match count {
                1 => folder.join(format!("{name}.{ENDING}")),
                _ => folder.join(format!("{name} ({count}).{ENDING}")),
            };
            let mut file = match fs::File::create_new(&path) {
                Ok(file) => file,
                // Windows does not say "exists" for a folder of that name.
                Err(_) if fs::symlink_metadata(&path).is_ok() => continue,
                Err(e) => return Err(e),
            };
            let written = file
                .write_all(&content)
                .and_then(|_| make_executable(&file));
            if written.is_err() {
                drop(file);
                let _ = fs::remove_file(&path);
            }
            return written;
        }
        Err(io::ErrorKind::AlreadyExists.into())
    }
}

fn base_name(title: &str) -> String {
    let mut short: String = title.chars().take(80).collect();
    // Linux counts bytes, and the number and the ending still have to fit.
    while short.len() > 200 {
        short.pop();
    }
    match file_name(&short) {
        name if name.is_empty() => "Spiel".into(),
        name => name,
    }
}

/// The shortcuts for the game in the folder itself.
fn ours(folder: &Path, id: &str) -> Vec<PathBuf> {
    if !usable(id) {
        return Vec::new();
    }
    let link = link(id);
    let entries = fs::read_dir(folder).into_iter().flatten().flatten();
    entries
        .filter(|entry| entry.file_type().is_ok_and(|kind| kind.is_file()))
        .map(|entry| entry.path())
        .filter(|path| {
            path.extension()
                .is_some_and(|e| e.eq_ignore_ascii_case(ENDING))
                && read(path).is_some_and(|text| text.lines().any(|line| opens(line, &link)))
        })
        .collect()
}

#[cfg(windows)]
fn opens(line: &str, link: &str) -> bool {
    line.strip_prefix("URL=") == Some(link)
}

/// The program may have been somewhere else when the shortcut was made.
#[cfg(not(windows))]
fn opens(line: &str, link: &str) -> bool {
    line.strip_prefix("Exec=\"")
        .and_then(|rest| rest.strip_suffix(link))
        .is_some_and(|program| program.ends_with("\" "))
}

fn read(path: &Path) -> Option<String> {
    let mut bytes = Vec::new();
    let file = fs::File::open(path).ok()?;
    file.take(LARGEST + 1).read_to_end(&mut bytes).ok()?;
    if bytes.len() as u64 > LARGEST {
        return None;
    }
    Some(match bytes.strip_prefix(&[0xff, 0xfe]) {
        Some(wide) => {
            let units = wide.as_chunks::<2>().0.iter();
            let units: Vec<u16> = units.map(|u| u16::from_le_bytes(*u)).collect();
            String::from_utf16_lossy(&units)
        }
        None => String::from_utf8_lossy(&bytes).into_owned(),
    })
}

fn delete(files: &[PathBuf]) -> Result<(), String> {
    let mut result = Ok(());
    for file in files {
        if fs::remove_file(file).is_err_and(|e| e.kind() != io::ErrorKind::NotFound) {
            result = Err(NOT_DELETED.into());
        }
    }
    result
}

/// The folder in the start menu is ours, and only goes while it is empty. On Linux it is the
/// one of all programs.
fn remove_menu_folder(folder: &Path) {
    if cfg!(windows) {
        let _ = fs::remove_dir(folder);
    }
}

#[cfg(windows)]
fn icon_of(picture: Option<&[u8]>) -> &[u8] {
    picture
        .filter(|p| p.starts_with(&[0, 0, 1, 0]))
        .unwrap_or(OWN_ICON)
}

#[cfg(not(windows))]
fn icon_of(picture: Option<&[u8]>) -> &[u8] {
    picture
        .filter(|p| p.starts_with(b"\x89PNG\r\n\x1a\n") || p.starts_with(&[0xff, 0xd8, 0xff]))
        .unwrap_or(OWN_ICON)
}

#[cfg(windows)]
fn content(id: &str, _title: &str, icon: &Path) -> io::Result<Vec<u8>> {
    let icon = icon.to_str().ok_or(io::ErrorKind::InvalidInput)?;
    let text = format!(
        "[InternetShortcut]\r\nURL={}\r\nIconFile={icon}\r\nIconIndex=0\r\n",
        link(id)
    );
    // Windows reads anything else as its local code page.
    Ok(match text.is_ascii() {
        true => text.into_bytes(),
        false => [0xfeff]
            .into_iter()
            .chain(text.encode_utf16())
            .flat_map(u16::to_le_bytes)
            .collect(),
    })
}

#[cfg(not(windows))]
fn content(id: &str, title: &str, icon: &Path) -> io::Result<Vec<u8>> {
    // An AppImage runs from a place that is gone afterwards.
    let program = match std::env::var_os("APPIMAGE") {
        Some(image) => PathBuf::from(image),
        None => std::env::current_exe()?,
    };
    let text = |path: &Path| {
        let text = path.to_str().filter(|t| !t.chars().any(char::is_control));
        text.map(str::to_owned)
            .ok_or(io::Error::from(io::ErrorKind::InvalidInput))
    };
    Ok(desktop_entry(&text(&program)?, title, &text(icon)?, &link(id)).into_bytes())
}

/// `program` and `icon` must be free of control characters.
#[cfg(not(windows))]
fn desktop_entry(program: &str, title: &str, icon: &str, link: &str) -> String {
    let value = |text: &str| text.replace('\\', "\\\\");
    let title: String = title
        .chars()
        .map(|c| if c.is_control() { ' ' } else { c })
        .collect();
    // Inside quotes of "Exec", and "%" starts a field code.
    let mut quoted = String::new();
    for c in program.chars() {
        match c {
            '"' | '`' | '$' | '\\' => quoted.push('\\'),
            '%' => quoted.push('%'),
            _ => {}
        }
        quoted.push(c);
    }
    format!(
        "[Desktop Entry]\nType=Application\nName={}\nExec=\"{}\" {link}\nIcon={}\nTerminal=false\nCategories=Game;\n",
        value(title.trim()),
        value(&quoted),
        value(icon),
    )
}

#[cfg(unix)]
fn make_executable(file: &fs::File) -> io::Result<()> {
    use std::os::unix::fs::PermissionsExt;
    file.set_permissions(fs::Permissions::from_mode(0o755))
}

#[cfg(not(unix))]
fn make_executable(_: &fs::File) -> io::Result<()> {
    Ok(())
}

/// Explorer keeps icons it has once read.
#[cfg(windows)]
fn icons_changed() {
    use windows_sys::Win32::UI::Shell::{SHCNE_ASSOCCHANGED, SHCNF_IDLIST, SHChangeNotify};
    // SAFETY: this event takes no items.
    unsafe {
        SHChangeNotify(
            SHCNE_ASSOCCHANGED as _,
            SHCNF_IDLIST,
            std::ptr::null(),
            std::ptr::null(),
        )
    };
}

#[cfg(not(windows))]
fn icons_changed() {}

#[cfg(test)]
#[path = "shortcuts_tests.rs"]
mod tests;
