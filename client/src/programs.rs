//! Finds out which file starts a game, starts it, and reads its icon.

use std::{
    fs, io,
    path::{Path, PathBuf},
    process::{Command, Stdio},
};

const DEEPEST: usize = 6;
const HELPERS: [&str; 9] = [
    "unins", "setup", "install", "crash", "redist", "dxweb", "vc_", "dotnet", "updater",
];

/// Files that start something, best guess first. Relative to the game's folder, with "/" between folders.
pub fn candidates(folder: &Path, title: &str) -> Vec<String> {
    let mut found = Vec::new();
    collect(folder, "", 0, &mut found);
    found.sort_by_cached_key(|path| (rank(path, title), path.to_lowercase()));
    found
}

/// The program that is clearly the right one. None means that the user has to choose.
pub fn obvious(candidates: &[String], title: &str) -> Option<String> {
    let games: Vec<&String> = candidates
        .iter()
        .filter(|path| rank(path, title).0 < HELPER)
        .collect();
    match games[..] {
        [] => None,
        [only] => Some(only.clone()),
        [first, second, ..] => {
            let best = rank(first, title);
            (best.0 < 2 && best != rank(second, title)).then(|| first.clone())
        }
    }
}

/// The fit of installers, crash reporters and the like, which nobody wants to play.
const HELPER: u8 = 3;

/// How well the name fits, then how deep it lies.
fn rank(path: &str, title: &str) -> (u8, usize) {
    let (_, name) = path.rsplit_once('/').unwrap_or(("", path));
    let stem = name.rsplit_once('.').map_or(name, |(stem, _)| stem);
    let (lower, wanted) = (stem.to_lowercase(), title.to_lowercase());
    let name = plain(stem);
    let title = plain(title);
    let fit = if name == title {
        0
    } else if name.len() > 2 && (name.contains(&title) || title.contains(&name)) {
        1
    } else {
        2
    };
    // "Crash Bandicoot.exe" is not a crash reporter, but "GothicSetup.exe" is an installer.
    let mut helpers = HELPERS.iter().filter(|h| lower.contains(*h)).peekable();
    let helper = helpers.peek().is_some() && (fit == 2 || helpers.any(|h| !wanted.contains(h)));
    let fit = if helper && fit > 0 { HELPER } else { fit };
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
    let Some((_, ending)) = name.rsplit_once('.') else {
        return false;
    };
    if cfg!(windows) {
        ending == "exe"
    } else {
        ["x86_64", "x86", "sh", "appimage"].contains(&ending)
    }
}

/// Returns once the started program has ended.
pub type Wait = Box<dyn FnOnce() + Send>;

/// Starts the program in its own folder, where most games expect to be.
pub fn start(program: &Path, arguments: Option<&str>) -> io::Result<Wait> {
    let folder = program.parent().ok_or(io::ErrorKind::NotFound)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        // ZIP archives made on Windows do not know which files are programs.
        let mode = fs::metadata(program)?.permissions().mode();
        fs::set_permissions(program, fs::Permissions::from_mode(mode | 0o100))?;
    }
    let mut command = Command::new(program);
    if let Some(arguments) = arguments {
        // Windows programs take their command line apart themselves.
        #[cfg(windows)]
        std::os::windows::process::CommandExt::raw_arg(&mut command, arguments);
        #[cfg(not(windows))]
        command.args(split(arguments));
    }
    let result = quiet(&mut command).current_dir(folder).spawn();
    #[cfg(windows)]
    {
        const ELEVATION_REQUIRED: i32 = 740;
        if matches!(&result, Err(e) if e.raw_os_error() == Some(ELEVATION_REQUIRED)) {
            return elevated(program, arguments, folder);
        }
    }
    let mut child = result?;
    Ok(Box::new(move || {
        let _ = child.wait();
    }))
}

/// Takes arguments apart as a shell would, but nothing is ever run or expanded. Quotes group,
/// and a backslash escapes outside of single quotes. An unclosed quote runs to the end.
#[cfg(any(not(windows), test))]
fn split(line: &str) -> Vec<String> {
    let mut arguments = Vec::new();
    let mut argument: Option<String> = None;
    let mut quote = None;
    let mut chars = line.chars();
    while let Some(c) = chars.next() {
        match c {
            '\\' if quote != Some('\'') => {
                let escaped = chars.next().unwrap_or('\\');
                argument.get_or_insert_default().push(escaped);
            }
            _ if quote == Some(c) => quote = None,
            '"' | '\'' if quote.is_none() => {
                quote = Some(c);
                // "" is an argument as well.
                argument.get_or_insert_default();
            }
            _ if quote.is_none() && c.is_whitespace() => arguments.extend(argument.take()),
            _ => argument.get_or_insert_default().push(c),
        }
    }
    arguments.extend(argument);
    arguments
}

/// Only the shell can ask the user for administrator rights.
#[cfg(windows)]
fn elevated(program: &Path, arguments: Option<&str>, folder: &Path) -> io::Result<Wait> {
    use std::os::windows::{
        ffi::OsStrExt,
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
    };
    use windows_sys::Win32::{
        System::{
            Com::{
                COINIT_APARTMENTTHREADED, COINIT_DISABLE_OLE1DDE, CoInitializeEx, CoUninitialize,
            },
            Threading::{INFINITE, WaitForSingleObject},
        },
        UI::{
            Shell::{
                SEE_MASK_NOASYNC, SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW, ShellExecuteExW,
            },
            WindowsAndMessaging::SW_SHOWNORMAL,
        },
    };

    let wide = |text: &std::ffi::OsStr| text.encode_wide().chain([0]).collect::<Vec<u16>>();
    let (file, folder) = (wide(program.as_os_str()), wide(folder.as_os_str()));
    let verb = wide("runas".as_ref());
    let parameters = arguments.map(|a| wide(a.as_ref()));
    // SAFETY: all fields of this C structure may be zero.
    let mut info: SHELLEXECUTEINFOW = unsafe { std::mem::zeroed() };
    info.cbSize = size_of::<SHELLEXECUTEINFOW>() as u32;
    // NOASYNC, as this thread has no message loop.
    info.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC;
    info.lpVerb = verb.as_ptr();
    info.lpFile = file.as_ptr();
    if let Some(parameters) = &parameters {
        info.lpParameters = parameters.as_ptr();
    }
    info.lpDirectory = folder.as_ptr();
    info.nShow = SW_SHOWNORMAL;
    // SAFETY: the strings end in zero and live until the call returns. The shell asks for COM,
    // which is only closed again if it was opened here.
    let (started, error) = unsafe {
        let com = CoInitializeEx(
            std::ptr::null(),
            (COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE) as u32,
        );
        let started = ShellExecuteExW(&mut info);
        let error = io::Error::last_os_error();
        if com >= 0 {
            CoUninitialize();
        }
        (started, error)
    };
    if started == 0 {
        return Err(error);
    }
    // SAFETY: with NOCLOSEPROCESS the handle is ours to close, which dropping it does.
    let process =
        (!info.hProcess.is_null()).then(|| unsafe { OwnedHandle::from_raw_handle(info.hProcess) });
    Ok(Box::new(move || {
        // Without a handle, there is nothing to wait for.
        if let Some(process) = process {
            // SAFETY: the handle is open until the end of this block.
            unsafe { WaitForSingleObject(process.as_raw_handle(), INFINITE) };
        }
    }))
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
        assert_eq!(clear(&["unins000.exe", "a.exe"]).unwrap(), "a.exe");
        assert_eq!(clear(&["setup.exe", "CrashReporter.exe"]), None);
        assert_eq!(clear(&["unins000.exe"]), None);
        assert_eq!(
            clear(&["GothicIISetup.exe", "GothicII.exe"]).unwrap(),
            "GothicII.exe"
        );
    }

    #[test]
    fn helpers_come_last_unless_they_are_the_game() {
        let folder = std::env::temp_dir().join(format!("archieve-{}-helpers", std::process::id()));
        fs::create_dir_all(&folder).unwrap();
        let ending = if cfg!(windows) { "exe" } else { "sh" };
        let name = |stem: &str| format!("{stem}.{ending}");
        for stem in ["Crash Bandicoot", "CrashReporter", "setup", "zzz"] {
            fs::write(folder.join(name(stem)), b"").unwrap();
        }
        let found = candidates(&folder, "Crash Bandicoot");
        assert_eq!(
            found,
            ["Crash Bandicoot", "zzz", "CrashReporter", "setup"].map(name)
        );
        assert_eq!(
            obvious(&found, "Crash Bandicoot"),
            Some(name("Crash Bandicoot"))
        );
    }

    #[test]
    fn arguments_are_taken_apart_without_a_shell() {
        let cases: [(&str, &[&str]); 9] = [
            ("", &[]),
            ("  -window \t -w 800 ", &["-window", "-w", "800"]),
            (r#"-name "a b" 'c d'"#, &["-name", "a b", "c d"]),
            (r#"--dir="My Games"/x"#, &["--dir=My Games/x"]),
            (r#""" ''"#, &["", ""]),
            (r#"a\ b \"c "d\"e""#, &["a b", "\"c", "d\"e"]),
            (r#"'a\b "c"' "it's""#, &[r#"a\b "c""#, "it's"]),
            (r#"-a "open end  "#, &["-a", "open end  "]),
            (r"$HOME *.txt; x\", &["$HOME", "*.txt;", "x\\"]),
        ];
        for (line, expected) in cases {
            assert_eq!(split(line), expected, "{line}");
        }
    }

    #[test]
    fn a_file_without_an_icon_has_none() {
        assert_eq!(icon(&PathBuf::from("Cargo.toml")), None);
    }
}
