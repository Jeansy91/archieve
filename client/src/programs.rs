//! Finds out which file starts a game, starts it, and reads its icon.

use std::{
    fs, io,
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
};

const DEEPEST: usize = 6;

/// Files that start something, best guess first. Relative to the game's folder, with "/" between folders.
pub fn candidates(folder: &Path, title: &str) -> Vec<String> {
    let mut found = Vec::new();
    collect(folder, "", 0, &mut found);
    found.sort_by_cached_key(|path| (rank(path, title), path.to_lowercase()));
    found
}

/// The program that is clearly the right one. None means that the user has to choose.
pub fn obvious(candidates: &[String], title: &str) -> Option<String> {
    match candidates {
        [] => None,
        [only] => Some(only.clone()),
        [first, second, ..] => {
            let best = rank(first, title);
            (best.0 < 2 && best != rank(second, title)).then(|| first.clone())
        }
    }
}

/// How well the name fits, then how deep it lies.
fn rank(path: &str, title: &str) -> (u8, usize) {
    let (_, name) = path.rsplit_once('/').unwrap_or(("", path));
    let name = plain(name.rsplit_once('.').map_or(name, |(stem, _)| stem));
    let title = plain(title);
    let fit = if name == title {
        0
    } else if name.len() > 2 && (name.contains(&title) || title.contains(&name)) {
        1
    } else {
        2
    };
    (fit, path.matches('/').count())
}

fn plain(text: &str) -> String {
    text.chars()
        .filter(|c| c.is_alphanumeric())
        .flat_map(char::to_lowercase)
        .collect()
}

fn collect(folder: &Path, prefix: &str, depth: usize, found: &mut Vec<String>) {
    for entry in fs::read_dir(folder).into_iter().flatten().flatten() {
        let Ok(kind) = entry.file_type() else {
            continue;
        };
        let Ok(name) = entry.file_name().into_string() else {
            continue;
        };
        let path = format!("{prefix}{name}");
        if kind.is_dir() && depth < DEEPEST && !is_helper_folder(&name) {
            collect(&entry.path(), &format!("{path}/"), depth + 1, found);
        } else if kind.is_file() && is_program(&name) {
            found.push(path);
        }
    }
}

fn is_helper_folder(name: &str) -> bool {
    let name = plain(name);
    ["redist", "directx", "dotnet", "prerequisites", "support"]
        .iter()
        .any(|part| name.contains(part))
}

fn is_program(name: &str) -> bool {
    let name = name.to_lowercase();
    let Some((stem, ending)) = name.rsplit_once('.') else {
        return false;
    };
    let starts = if cfg!(windows) {
        ending == "exe"
    } else {
        ["x86_64", "x86", "sh", "appimage"].contains(&ending)
    };
    // Installers, crash reporters and the like, which nobody wants to play.
    let helpers = [
        "unins", "setup", "install", "crash", "redist", "dxweb", "vc_", "dotnet", "updater",
    ];
    starts && !helpers.iter().any(|h| stem.contains(h))
}

/// Starts the program in its own folder, where most games expect to be.
pub fn start(program: &Path) -> io::Result<Child> {
    let folder = program.parent().ok_or(io::ErrorKind::NotFound)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        // ZIP archives made on Windows do not know which files are programs.
        let mode = fs::metadata(program)?.permissions().mode();
        fs::set_permissions(program, fs::Permissions::from_mode(mode | 0o100))?;
    }
    let result = quiet(&mut Command::new(program))
        .current_dir(folder)
        .spawn();
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const ELEVATION_REQUIRED: i32 = 740;
        const NO_WINDOW: u32 = 0x0800_0000;
        if matches!(&result, Err(e) if e.raw_os_error() == Some(ELEVATION_REQUIRED)) {
            // Only the shell can ask the user for administrator rights. The paths are
            // handed over as variables, so that no name is taken for a command.
            return quiet(&mut Command::new("powershell.exe"))
                .args(["-NoProfile", "-NonInteractive", "-Command"])
                .arg("Start-Process -FilePath $env:ARCHIEVE_PROGRAM -WorkingDirectory $env:ARCHIEVE_FOLDER -Wait")
                .env("ARCHIEVE_PROGRAM", program)
                .env("ARCHIEVE_FOLDER", folder)
                .creation_flags(NO_WINDOW)
                .spawn();
        }
    }
    result
}

fn quiet(command: &mut Command) -> &mut Command {
    command
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
}

/// The icon that Windows shows for the program, as an ".ico" file.
pub fn icon(program: &PathBuf) -> Option<Vec<u8>> {
    let file = pelite::FileMap::open(program).ok()?;
    let resources = pelite::PeFile::from_bytes(&file).ok()?.resources().ok()?;
    let (_, group) = resources.icons().find_map(Result::ok)?;
    let mut bytes = Vec::new();
    group.write(&mut bytes).ok()?;
    Some(bytes)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_program_is_only_chosen_when_it_is_clear() {
        let list = |paths: &[&str]| -> Vec<String> {
            let mut list: Vec<String> = paths.iter().map(|p| p.to_string()).collect();
            list.sort_by_cached_key(|p| (rank(p, "Gothic II"), p.to_lowercase()));
            list
        };
        let clear = |paths: &[&str]| obvious(&list(paths), "Gothic II");
        assert_eq!(clear(&["start.exe"]).unwrap(), "start.exe");
        assert_eq!(
            clear(&["System/Gothic2.exe", "Gothic II.exe", "Tool.exe"]).unwrap(),
            "Gothic II.exe"
        );
        // The large engines put the real program deeper, next to a small starter.
        assert_eq!(
            clear(&["Bin/Win64/GothicII-Shipping.exe", "GothicII.exe"]).unwrap(),
            "GothicII.exe"
        );
        assert_eq!(clear(&["GothicII_x64.exe", "GothicII_x86.exe"]), None);
        assert_eq!(clear(&["a.exe", "b.exe"]), None);
        assert_eq!(clear(&[]), None);
    }

    #[test]
    fn a_file_without_an_icon_has_none() {
        assert_eq!(icon(&PathBuf::from("Cargo.toml")), None);
    }
}
