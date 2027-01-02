use std::sync::{
    Arc,
    atomic::{AtomicU32, Ordering},
};

use super::*;
use crate::games::tests::{ID, Setup};

const BOTH: Places = Places {
    desktop: true,
    menu: true,
};
const DESKTOP: Places = Places {
    desktop: true,
    menu: false,
};
const NONE: Places = Places {
    desktop: false,
    menu: false,
};

fn root() -> PathBuf {
    static COUNT: AtomicU32 = AtomicU32::new(0);
    let count = COUNT.fetch_add(1, Ordering::Relaxed);
    let root =
        std::env::temp_dir().join(format!("archieve-shortcuts-{}-{count}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    fs::create_dir_all(&root).unwrap();
    root
}

/// In a folder whose name needs more than ASCII. The desktop exists, the menu does not.
fn setup(root: &Path) -> Shortcuts {
    let root = root.join("Jürgen 漢字");
    fs::create_dir_all(root.join("desktop")).unwrap();
    Shortcuts::new(
        Some(root.join("desktop")),
        Some(root.join("menu")),
        root.join("icons"),
    )
}

fn names(folder: &Option<PathBuf>) -> Vec<String> {
    let entries = fs::read_dir(folder.as_ref().unwrap());
    let mut names: Vec<String> = entries
        .into_iter()
        .flatten()
        .map(|e| e.unwrap().file_name().into_string().unwrap())
        .collect();
    names.sort();
    names
}

fn file(name: &str) -> String {
    format!("{name}.{ENDING}")
}

#[test]
fn only_our_exact_links_count() {
    for (text, id) in [
        ("archieve://start/a1", "a1"),
        ("archieve://start/a1/", "a1"),
        ("ARCHIEVE://Start/0f-A9", "0f-A9"),
    ] {
        assert_eq!(parse_link(text).as_deref(), Some(id), "{text}");
    }
    let long = link(&"a".repeat(65));
    for text in [
        "",
        "--hidden",
        "a1",
        "archieve://start",
        "archieve://start/",
        "archieve://start//",
        "archieve://start/a1//",
        "archieve://start//a1",
        "archieve:start/a1",
        "archieve:/start/a1",
        "archieve:///start/a1",
        "archieves://start/a1",
        "http://start/a1",
        "archieve://stop/a1",
        "archieve://start.evil/a1",
        "archieve://user@start/a1",
        "archieve://start:80/a1",
        "archieve://start/a1/b2",
        "archieve://start/a1/..",
        "archieve://start/..",
        "archieve://start/a1?x=1",
        "archieve://start/a1#x",
        "archieve://start/%61%31",
        "archieve://start/a1%00",
        "archieve://start/a1\n",
        "archieve://start/a1 ",
        " archieve://start/a1",
        "archieve://start/a1\" --hidden",
        "archieve://start/g1",
        "archieve://start/ａ１",
        "archieve://startü/a1",
        "archieve://star\u{fc}/a1",
        &long,
    ] {
        assert_eq!(parse_link(text), None, "{text:?}");
    }
    assert!(parse_link(&link(&"a".repeat(64))).is_some());
    let arguments = [
        "archieve.exe",
        "--x",
        "archieve://start/b2",
        "archieve://start/c3",
    ];
    assert_eq!(link_in(arguments.iter()).as_deref(), Some("b2"));
    assert_eq!(link_in(["archieve.exe"].iter()), None);
}

#[test]
fn shortcuts_are_created_and_deleted() {
    let root = root();
    let shortcuts = setup(&root);
    assert_eq!(shortcuts.places(ID), NONE);
    shortcuts.set(ID, "Über 漢字", BOTH, None).unwrap();
    assert_eq!(shortcuts.places(ID), BOTH);
    assert_eq!(shortcuts.places("b2"), NONE);
    assert_eq!(names(&shortcuts.desktop), [file("Über 漢字")]);
    assert_eq!(names(&shortcuts.menu), [file("Über 漢字")]);
    assert_eq!(fs::read(shortcuts.icon_file(ID)).unwrap(), OWN_ICON);

    // What is there is left alone, even under another title.
    shortcuts.set(ID, "Anders", BOTH, None).unwrap();
    assert_eq!(names(&shortcuts.desktop), [file("Über 漢字")]);

    shortcuts.set(ID, "Über 漢字", DESKTOP, None).unwrap();
    assert_eq!(shortcuts.places(ID), DESKTOP);
    assert!(shortcuts.icon_file(ID).is_file());
    // Only the folder of Windows is ours.
    assert_eq!(shortcuts.menu.as_ref().unwrap().exists(), !cfg!(windows));

    shortcuts.remove(ID);
    assert_eq!(shortcuts.places(ID), NONE);
    assert!(names(&shortcuts.desktop).is_empty());
    assert!(!shortcuts.icon_file(ID).exists());
}

#[test]
fn nothing_foreign_is_overwritten_or_deleted() {
    let root = root();
    let shortcuts = setup(&root);
    let desktop = shortcuts.desktop.clone().unwrap();
    let mine = desktop.join(file("Spiel"));
    fs::write(&mine, "mine").unwrap();
    fs::create_dir(desktop.join(file("Spiel (2)"))).unwrap();
    // Names our link, but does not open it.
    let note = desktop.join(file("Notiz"));
    fs::write(&note, format!("Comment={}\n", link(ID))).unwrap();

    shortcuts.set(ID, "Spiel", DESKTOP, None).unwrap();
    let created = desktop.join(file("Spiel (3)"));
    assert!(created.is_file());

    // Renamed, it is still ours.
    let renamed = desktop.join(file("Mein Liebling"));
    fs::rename(&created, &renamed).unwrap();
    assert_eq!(shortcuts.places(ID), DESKTOP);
    shortcuts.set(ID, "Spiel", DESKTOP, None).unwrap();
    assert!(!created.exists());

    shortcuts.remove(ID);
    assert!(!renamed.exists());
    assert_eq!(fs::read_to_string(&mine).unwrap(), "mine");
    assert!(note.is_file());
}

#[test]
fn large_files_and_other_endings_are_not_looked_at() {
    let root = root();
    let shortcuts = setup(&root);
    let desktop = shortcuts.desktop.clone().unwrap();
    shortcuts.set(ID, "Spiel", DESKTOP, None).unwrap();
    let path = desktop.join(file("Spiel"));
    let mut content = fs::read(&path).unwrap();
    fs::rename(&path, desktop.join("Spiel.txt")).unwrap();
    assert_eq!(shortcuts.places(ID), NONE);
    content.resize(LARGEST as usize + 2, b' ');
    fs::write(&path, content).unwrap();
    assert_eq!(shortcuts.places(ID), NONE);
}

#[test]
fn a_missing_desktop_is_not_created() {
    let root = root();
    let shortcuts = Shortcuts::new(Some(root.join("desktop")), None, root.join("icons"));
    assert_eq!(
        shortcuts.set(ID, "Spiel", BOTH, None),
        Err(NOT_CREATED.into())
    );
    assert!(!root.join("desktop").exists());
}

#[test]
fn titles_become_safe_names() {
    assert_eq!(base_name("..."), "Spiel");
    assert_eq!(base_name("a/b:c\nd"), "a_b_c_d");
    assert_eq!(base_name(&"a".repeat(100)).len(), 80);
    assert_eq!(base_name(&"漢".repeat(100)).chars().count(), 66);
    let root = root();
    let shortcuts = setup(&root);
    let title = "Böse\nExec=rm -rf ~\r\nURL=x\u{0}";
    shortcuts.set(ID, title, DESKTOP, None).unwrap();
    assert_eq!(shortcuts.places(ID), DESKTOP);
    let path = ours(shortcuts.desktop.as_ref().unwrap(), ID).remove(0);
    let text = read(&path).unwrap();
    assert_eq!(
        text.lines().count(),
        if cfg!(windows) { 4 } else { 7 },
        "{text}"
    );
}

#[test]
fn the_icon_follows_the_picture() {
    let root = root();
    let shortcuts = setup(&root);
    let picture: &[u8] = if cfg!(windows) {
        &[0, 0, 1, 0, 7]
    } else {
        b"\x89PNG\r\n\x1a\nx"
    };
    // Without a shortcut, there is no icon to keep.
    shortcuts.refresh_icon(ID, Some(picture));
    assert!(!shortcuts.icon_file(ID).exists());
    shortcuts
        .set(ID, "Spiel", DESKTOP, Some(b"RIFF cover"))
        .unwrap();
    assert_eq!(fs::read(shortcuts.icon_file(ID)).unwrap(), OWN_ICON);
    shortcuts.refresh_icon(ID, Some(picture));
    assert_eq!(fs::read(shortcuts.icon_file(ID)).unwrap(), picture);
}

#[cfg(not(windows))]
#[test]
fn desktop_entries_are_escaped() {
    let entry = desktop_entry(
        r#"/opt/a "b" $c `d` \e 100%"#,
        " Titel\\n\nExec=böse\t ",
        r"/icons\x.png",
        "archieve://start/a1",
    );
    assert_eq!(
        entry.lines().collect::<Vec<_>>(),
        [
            "[Desktop Entry]",
            "Type=Application",
            r"Name=Titel\\n Exec=böse",
            r#"Exec="/opt/a \\"b\\" \\$c \\`d\\` \\\\e 100%%" archieve://start/a1"#,
            r"Icon=/icons\\x.png",
            "Terminal=false",
            "Categories=Game;",
        ]
    );
}

#[cfg(unix)]
#[test]
fn desktop_entries_can_be_run() {
    use std::os::unix::fs::PermissionsExt;
    let root = root();
    let shortcuts = setup(&root);
    shortcuts.set(ID, "Spiel", DESKTOP, None).unwrap();
    let path = ours(shortcuts.desktop.as_ref().unwrap(), ID).remove(0);
    assert_eq!(
        fs::metadata(path).unwrap().permissions().mode() & 0o777,
        0o755
    );
}

#[tokio::test]
async fn installing_creates_them_and_uninstalling_removes_them() {
    let Setup {
        root,
        games,
        connection,
        remote,
        folder,
    } = Setup::new().await;
    let games = Arc::into_inner(games).unwrap();
    let games = Arc::new(games.with_shortcuts(setup(&root)));
    let setup = Setup {
        root,
        games: games.clone(),
        connection,
        remote,
        folder,
    };
    assert!(games.set_shortcuts(ID, BOTH).is_err(), "not installed yet");
    // A broken archive makes the first attempt fail.
    setup.package("bad.zip", true, &[("bad.zip", b"no zip")]);
    games
        .prepare_with(ID, "Spiel", None, None, Some(DESKTOP))
        .unwrap();
    games.install(&setup.connection, ID).await;
    assert!(games.shortcuts_of(ID).is_err());
    // The next one, without a word about them, keeps what was wanted.
    *setup.remote.lock().unwrap() = Default::default();
    setup.package("setup.bin", false, &[("setup.bin", b"x")]);
    games.prepare(ID, "Spiel", None, None).unwrap();
    games.install(&setup.connection, ID).await;
    assert_eq!(
        games.installed(),
        [ID],
        "{:?}",
        games.progress(ID).and_then(|p| p.error)
    );
    assert_eq!(games.shortcuts_of(ID), Ok(DESKTOP));
    games.set_shortcuts(ID, BOTH).unwrap();
    assert_eq!(games.shortcuts_of(ID), Ok(BOTH));
    games.uninstall(ID).await.unwrap();
    assert!(games.shortcuts_of(ID).is_err());
    let shortcuts = self::setup(&setup.root);
    assert_eq!(shortcuts.places(ID), NONE);
}

/// An icon of 32x32 pixels, all of them red.
#[cfg(windows)]
fn red_icon() -> Vec<u8> {
    let mut icon = Vec::new();
    // The directory with its only entry.
    for value in [0u16, 1, 1] {
        icon.extend(value.to_le_bytes());
    }
    icon.extend([32, 32, 0, 0]);
    for value in [1u16, 32] {
        icon.extend(value.to_le_bytes());
    }
    for value in [40u32 + 4096 + 128, 22] {
        icon.extend(value.to_le_bytes());
    }
    // The bitmap header, whose height counts the mask too.
    for value in [40u32, 32, 64] {
        icon.extend(value.to_le_bytes());
    }
    for value in [1u16, 32] {
        icon.extend(value.to_le_bytes());
    }
    icon.extend([0; 6 * 4]);
    icon.extend([0, 0, 255, 255].repeat(32 * 32));
    icon.extend([0; 128]);
    icon
}

/// The colour in the middle of the icon the shell shows for the file, `u32::MAX` without one.
/// Not its location is asked for: the shell reads the icon of a ".url" file itself and answers
/// with an empty one.
#[cfg(windows)]
fn shell_colour(shortcut: &Path) -> u32 {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::{
        Graphics::Gdi::{
            BITMAP, CreateCompatibleDC, DeleteDC, DeleteObject, GetObjectW, GetPixel, SelectObject,
        },
        System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx, CoUninitialize},
        UI::{
            Shell::{SHFILEINFOW, SHGFI_ICON, SHGetFileInfoW},
            WindowsAndMessaging::{DestroyIcon, GetIconInfo, ICONINFO},
        },
    };
    let path: Vec<u16> = shortcut.as_os_str().encode_wide().chain([0]).collect();
    // SAFETY: all fields of these C structures may be zero.
    let (mut info, mut parts, mut size): (SHFILEINFOW, ICONINFO, BITMAP) =
        unsafe { std::mem::zeroed() };
    let mut colour = u32::MAX;
    // SAFETY: the path ends in zero, and every size is the one of its structure. The icon, its
    // bitmaps and the DC are released once, and the bitmap is deselected before. COM is only
    // closed if it was opened here.
    unsafe {
        let com = CoInitializeEx(std::ptr::null(), COINIT_APARTMENTTHREADED as u32);
        let answer = SHGetFileInfoW(
            path.as_ptr(),
            0,
            &mut info,
            size_of::<SHFILEINFOW>() as u32,
            SHGFI_ICON,
        );
        if answer != 0 && !info.hIcon.is_null() {
            if GetIconInfo(info.hIcon, &mut parts) != 0 {
                let read = GetObjectW(
                    parts.hbmColor,
                    size_of::<BITMAP>() as i32,
                    (&raw mut size).cast(),
                );
                let dc = CreateCompatibleDC(std::ptr::null_mut());
                let before = SelectObject(dc, parts.hbmColor);
                if read != 0 && !before.is_null() {
                    colour = GetPixel(dc, size.bmWidth / 2, size.bmHeight / 2);
                    SelectObject(dc, before);
                }
                DeleteDC(dc);
                DeleteObject(parts.hbmColor);
                DeleteObject(parts.hbmMask);
            }
            DestroyIcon(info.hIcon);
        }
        if com >= 0 {
            CoUninitialize();
        }
    }
    colour
}

#[cfg(windows)]
#[test]
fn windows_reads_our_shortcuts() {
    let red = red_icon();
    for name in ["Jürgen 漢字", "plain"] {
        let folder = root().join(name);
        fs::create_dir_all(folder.join("desktop")).unwrap();
        let shortcuts = Shortcuts::new(Some(folder.join("desktop")), None, folder.join("icons"));
        shortcuts.set(ID, "Spiel", DESKTOP, Some(&red)).unwrap();
        let path = ours(&folder.join("desktop"), ID).remove(0);
        let colour = shell_colour(&path);
        assert!(
            colour == 0x0000ff,
            "in {name:?}: the icon has the colour {colour:#08x}. The file: {:?}",
            fs::read(&path).unwrap()
        );
    }
}
