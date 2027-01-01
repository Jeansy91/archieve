//! The games on this computer: downloading, unpacking, starting and removing them.

use std::{
    collections::HashMap,
    fs::{self, File},
    io::{self, Write},
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering},
    },
    time::{Duration, Instant},
};

use reqwest::StatusCode;
use serde::{Deserialize, Serialize};
use tokio::sync::watch;
use url::form_urlencoded;

use crate::{
    connection::{Connection, NOT_SAVED, UNREACHABLE, file_name, write_json},
    programs,
    unpack::{STOPPED, inside, unpack, unpacked_size},
};

/// Where downloads wait inside the games folder until a game is complete.
const WORKSHOP: &str = ".archieve";
const INTERRUPTED: &str = "Die Installation wurde unterbrochen.";
const CHANGED: &str =
    "Die Dateien auf dem Server haben sich gerade geändert. Versuche es noch einmal.";
const SYSTEM: &str = if cfg!(windows) {
    "windows"
} else if cfg!(target_os = "macos") {
    "mac"
} else {
    "linux"
};

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
struct Saved {
    /// Where new games go.
    folder: Option<PathBuf>,
    games: Vec<Installed>,
    /// Not finished yet. They can go on after a restart.
    pending: Vec<Wanted>,
}

#[derive(Clone, Serialize, Deserialize)]
struct Installed {
    id: String,
    title: String,
    version: Option<String>,
    folder: PathBuf,
    /// What starts the game, relative to its folder. None if the user has to choose.
    program: Option<String>,
}

#[derive(Clone, Serialize, Deserialize)]
struct Wanted {
    id: String,
    title: String,
    /// None for the newest one.
    version: Option<String>,
}

#[derive(Clone, Copy, PartialEq, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum Status {
    Ready,
    Running,
    Waiting,
    Loading,
    Unpacking,
    Failed,
}

struct Job {
    status: Status,
    error: Option<String>,
    done: Arc<AtomicU64>,
    total: u64,
    stop: watch::Sender<bool>,
}

/// What the window shows of a game.
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Shown {
    id: String,
    title: String,
    version: Option<String>,
    status: Status,
    /// Bytes, while loading or unpacking.
    done: u64,
    total: u64,
    error: Option<String>,
    program: Option<String>,
    /// Changes with the picture. None if there is none.
    picture: Option<u64>,
}

#[derive(Serialize)]
pub struct Overview {
    folder: Option<PathBuf>,
    games: Vec<Shown>,
}

pub struct Games {
    file: PathBuf,
    pictures: PathBuf,
    saved: Mutex<Saved>,
    jobs: Mutex<HashMap<String, Job>>,
    running: Mutex<Vec<String>>,
    /// Games are installed one after the other.
    turn: tokio::sync::Mutex<()>,
    /// Tells the window to look again.
    changed: Box<dyn Fn() + Send + Sync>,
}

#[derive(Deserialize)]
struct Content {
    versions: Vec<Version>,
    packages: Vec<PackageInfo>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Version {
    version: Option<String>,
    system: String,
    is_newest: bool,
    packages: Vec<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PackageInfo {
    name: String,
    is_archive: bool,
}

#[derive(Deserialize)]
struct FileList {
    files: Vec<RemoteFile>,
}

#[derive(Clone, PartialEq, Serialize, Deserialize)]
struct RemoteFile {
    path: String,
    size: u64,
    version: String,
}

#[derive(PartialEq, Serialize, Deserialize)]
struct Package {
    name: String,
    is_archive: bool,
    files: Vec<RemoteFile>,
}

impl Games {
    pub fn load(folder: &Path, changed: impl Fn() + Send + Sync + 'static) -> Self {
        let file = folder.join("games.json");
        // A damaged file is kept, so that what was installed can still be looked up.
        let saved: Saved = match fs::read(&file) {
            Ok(bytes) => serde_json::from_slice(&bytes).unwrap_or_else(|_| {
                let _ = fs::rename(&file, folder.join("games.json.damaged"));
                Saved::default()
            }),
            Err(_) => Saved::default(),
        };
        let jobs = saved.pending.iter().map(|wanted| {
            let mut job = Job::new();
            job.status = Status::Failed;
            job.error = Some(INTERRUPTED.into());
            (wanted.id.clone(), job)
        });
        Self {
            jobs: Mutex::new(jobs.collect()),
            file,
            pictures: folder.join("pictures"),
            saved: Mutex::new(saved),
            running: Mutex::default(),
            turn: tokio::sync::Mutex::default(),
            changed: Box::new(changed),
        }
    }

    pub fn overview(&self) -> Overview {
        let saved = self.current();
        let jobs = self.jobs.lock().unwrap();
        let running = self.running.lock().unwrap();
        let installed = saved.games.iter().map(|game| Shown {
            id: game.id.clone(),
            title: game.title.clone(),
            version: game.version.clone(),
            status: if running.contains(&game.id) {
                Status::Running
            } else {
                Status::Ready
            },
            done: 0,
            total: 0,
            error: None,
            program: game.program.clone(),
            picture: self.picture_version(&game.id),
        });
        let pending = saved.pending.iter().filter_map(|wanted| {
            let job = jobs.get(&wanted.id)?;
            Some(Shown {
                id: wanted.id.clone(),
                title: wanted.title.clone(),
                version: wanted.version.clone(),
                status: job.status,
                done: job.done.load(Ordering::Relaxed),
                total: job.total,
                error: job.error.clone(),
                program: None,
                picture: self.picture_version(&wanted.id),
            })
        });
        let mut games: Vec<Shown> = installed.chain(pending).collect();
        games.sort_by_cached_key(|g| g.title.to_lowercase());
        Overview {
            folder: saved.folder,
            games,
        }
    }

    pub fn folder(&self) -> Option<PathBuf> {
        self.current().folder
    }

    /// Games that are already installed stay where they are.
    pub fn set_folder(&self, folder: PathBuf) -> Result<(), String> {
        fs::create_dir_all(folder.join(WORKSHOP)).map_err(|_| {
            "In diesen Ordner kann Archieve nicht schreiben. Wähle einen anderen.".to_string()
        })?;
        self.change(|saved| saved.folder = Some(folder))
    }

    /// Notes that the game is wanted. `install` then does the work.
    pub fn prepare(&self, id: &str, title: &str, version: Option<String>) -> Result<(), String> {
        // The id becomes the name of a folder.
        if id.is_empty() || !id.chars().all(|c| c.is_ascii_hexdigit() || c == '-') {
            return Err("Dieses Spiel gibt es nicht.".into());
        }
        if self.folder().is_none() {
            return Err("Wähle zuerst einen Ordner für deine Spiele.".into());
        }
        if self.current().games.iter().any(|g| g.id == id) {
            return Err("Dieses Spiel ist schon installiert.".into());
        }
        {
            let mut jobs = self.jobs.lock().unwrap();
            if jobs.get(id).is_some_and(|j| j.status != Status::Failed) {
                return Err("Dieses Spiel wird schon installiert.".into());
            }
            jobs.insert(id.into(), Job::new());
        }
        self.change(|saved| {
            saved.pending.retain(|w| w.id != id);
            saved.pending.push(Wanted {
                id: id.into(),
                title: title.into(),
                version,
            });
        })
    }

    pub async fn install(&self, connection: &Connection, id: &str) {
        let Some(mut stop) = self
            .jobs
            .lock()
            .unwrap()
            .get(id)
            .map(|j| j.stop.subscribe())
        else {
            return;
        };
        let result = {
            let turn = tokio::select! {
                turn = self.turn.lock() => Some(turn),
                _ = stop.wait_for(|stop| *stop) => None,
            };
            match turn {
                Some(_turn) => self.work(connection, id, &mut stop).await,
                None => Err(STOPPED.into()),
            }
        };
        match result {
            Ok(()) => {
                self.jobs.lock().unwrap().remove(id);
            }
            Err(_) if *stop.borrow() => self.forget(id),
            Err(error) => self.update(id, |job| {
                job.status = Status::Failed;
                job.error = Some(error);
            }),
        }
        (self.changed)();
    }

    /// Stops an installation, or gives up one that failed. What was loaded so far is removed.
    pub fn cancel(&self, id: &str) {
        let failed = {
            let jobs = self.jobs.lock().unwrap();
            let Some(job) = jobs.get(id) else { return };
            job.stop.send_replace(true);
            job.status == Status::Failed
        };
        // Otherwise `install` cleans up as soon as it has stopped.
        if failed {
            self.forget(id);
            (self.changed)();
        }
    }

    fn forget(&self, id: &str) {
        self.jobs.lock().unwrap().remove(id);
        let _ = self.change(|saved| saved.pending.retain(|w| w.id != id));
        if let Some(workshop) = self.workshop(id) {
            let _ = fs::remove_dir_all(workshop);
        }
        let _ = fs::remove_file(self.pictures.join(id));
    }

    fn workshop(&self, id: &str) -> Option<PathBuf> {
        Some(self.folder()?.join(WORKSHOP).join(id))
    }

    async fn work(
        &self,
        connection: &Connection,
        id: &str,
        stop: &mut watch::Receiver<bool>,
    ) -> Result<(), String> {
        let wanted = self.current().pending.into_iter().find(|w| w.id == id);
        let wanted = wanted.ok_or(INTERRUPTED)?;
        let games = self.folder().ok_or(INTERRUPTED)?;
        let workshop = games.join(WORKSHOP).join(id);

        let loaded = tokio::select! {
            loaded = self.load_packages(connection, &wanted, &workshop) => loaded,
            _ = stop.wait_for(|stop| *stop) => Err(STOPPED.into()),
        };
        let (version, packages) = loaded?;

        let game = workshop.join("game");
        self.unpack_packages(id, packages, &workshop, &game, stop.clone())
            .await?;

        let title = wanted.title.clone();
        let (folder, program) = blocking(move || {
            let program = programs::obvious(&programs::candidates(&game, &title), &title);
            let folder = settle(&game, &games, &title)?;
            let _ = fs::remove_dir_all(&workshop);
            Ok((folder, program))
        })
        .await
        .map_err(|e| not_written(&e))?;
        self.change(|saved| {
            saved.pending.retain(|w| w.id != id);
            saved.games.push(Installed {
                id: id.into(),
                title: wanted.title,
                version,
                folder: folder.clone(),
                program: program.clone(),
            });
        })?;
        self.take_icon(id, &folder, program.as_deref());
        Ok(())
    }

    /// Loads everything that is not there yet, and returns the version and its packages.
    async fn load_packages(
        &self,
        connection: &Connection,
        wanted: &Wanted,
        workshop: &Path,
    ) -> Result<(Option<String>, Vec<Package>), String> {
        let address = format!("/api/games/{}", wanted.id);
        self.load_picture(connection, &wanted.id, &address).await;
        let content: Content = connection.read(&format!("{address}/versions")).await?;
        let version = content
            .versions
            .into_iter()
            .find(|v| {
                v.system == SYSTEM
                    && match &wanted.version {
                        Some(_) => v.version == wanted.version,
                        None => v.is_newest,
                    }
            })
            .ok_or("Dieses Spiel lässt sich auf diesem Computer noch nicht installieren.")?;
        let mut packages = Vec::new();
        for name in version.packages {
            let package = query(&[("package", &name)]);
            let list: FileList = connection
                .read(&format!("{address}/files?{package}"))
                .await?;
            packages.push(Package {
                is_archive: content
                    .packages
                    .iter()
                    .any(|p| p.name == name && p.is_archive),
                files: list.files,
                name,
            });
        }

        // What an earlier attempt left is only of use if nothing has changed since.
        let plan = workshop.join("plan.json");
        let earlier = fs::read(&plan)
            .ok()
            .and_then(|bytes| serde_json::from_slice::<Vec<Package>>(&bytes).ok());
        if earlier.as_ref() != Some(&packages) {
            if workshop.exists() {
                fs::remove_dir_all(workshop).map_err(|e| not_written(&e))?;
            }
            write_json(&plan, &packages).map_err(|e| not_written(&e))?;
        }

        let mut files = Vec::new();
        for (index, package) in packages.iter().enumerate() {
            let folder = package_folder(workshop, index);
            for file in &package.files {
                let target =
                    inside(&folder, &file.path).ok_or("Der Server nennt ungültige Dateinamen.")?;
                let path = query(&[("package", &package.name), ("path", &file.path)]);
                files.push((file, target, format!("{address}/file?{path}")));
            }
        }
        let total = files.iter().map(|(file, ..)| file.size).sum();
        let there = files
            .iter()
            .map(|(file, target, _)| size_of(target).min(file.size))
            .sum::<u64>();
        check_space(workshop, total - there)?;
        let done = self.begin(&wanted.id, Status::Loading, total, there);
        for (file, target, path) in files {
            self.load_file(connection, file, &target, &path, &done)
                .await?;
        }
        Ok((version.version, packages))
    }

    /// Goes on where an earlier attempt stopped, and tries again when the connection breaks.
    async fn load_file(
        &self,
        connection: &Connection,
        file: &RemoteFile,
        target: &Path,
        path: &str,
        done: &AtomicU64,
    ) -> Result<(), String> {
        const ATTEMPTS: u32 = 6;
        if let Some(folder) = target.parent() {
            fs::create_dir_all(folder).map_err(|e| not_written(&e))?;
        }
        let mut output = File::options()
            .append(true)
            .create(true)
            .open(target)
            .map_err(|e| not_written(&e))?;
        let mut size = size_of(target);
        let mut failures = 0;
        let mut shown = Instant::now();
        while size != file.size {
            if size > file.size {
                return Err(CHANGED.into());
            }
            if failures > 0 {
                if failures == ATTEMPTS {
                    return Err(UNREACHABLE.into());
                }
                tokio::time::sleep(Duration::from_secs(1 << failures)).await;
            }
            failures += 1;
            let mut response = match connection.file(path, size, &file.version).await {
                Ok(response) => response,
                Err(None) => continue,
                Err(Some(error)) => return Err(error),
            };
            // Without a piece of the same version, both halves would not fit together.
            if size > 0 && response.status() != StatusCode::PARTIAL_CONTENT {
                return Err(CHANGED.into());
            }
            while let Ok(Some(bytes)) = response.chunk().await {
                output.write_all(&bytes).map_err(|e| not_written(&e))?;
                size += bytes.len() as u64;
                done.fetch_add(bytes.len() as u64, Ordering::Relaxed);
                failures = 0;
                if shown.elapsed() > Duration::from_millis(250) {
                    shown = Instant::now();
                    (self.changed)();
                }
            }
        }
        Ok(())
    }

    async fn unpack_packages(
        &self,
        id: &str,
        packages: Vec<Package>,
        workshop: &Path,
        game: &Path,
        stop: watch::Receiver<bool>,
    ) -> Result<(), String> {
        let archives: Vec<PathBuf> = packages
            .iter()
            .enumerate()
            .filter(|(_, package)| package.is_archive)
            .flat_map(|(index, package)| {
                let folder = package_folder(workshop, index);
                package
                    .files
                    .iter()
                    .filter_map(move |f| inside(&folder, &f.path))
            })
            .collect();
        let sizes = archives.clone();
        let total = blocking(move || sizes.iter().map(|a| unpacked_size(a)).sum())
            .await
            .map_err(|e| damaged(&e))?;
        check_space(workshop, total)?;
        let done = self.begin(id, Status::Unpacking, total, 0);

        let (workshop, game) = (workshop.to_path_buf(), game.to_path_buf());
        let work = blocking(move || {
            // Half a game from an earlier attempt.
            if game.exists() {
                fs::remove_dir_all(&game)?;
            }
            fs::create_dir_all(&game)?;
            let mut progress = |bytes| {
                done.fetch_add(bytes, Ordering::Relaxed);
                !*stop.borrow()
            };
            for (index, package) in packages.iter().enumerate() {
                let folder = package_folder(&workshop, index);
                for file in &package.files {
                    let source = inside(&folder, &file.path).ok_or(io::ErrorKind::InvalidData)?;
                    if package.is_archive {
                        unpack(&source, &game, &mut progress)?;
                        continue;
                    }
                    let target = inside(&game, &file.path).ok_or(io::ErrorKind::InvalidData)?;
                    fs::create_dir_all(target.parent().unwrap_or(&game))?;
                    fs::rename(source, target)?;
                }
            }
            Ok(())
        });
        tokio::pin!(work);
        loop {
            tokio::select! {
                result = &mut work => return result.map_err(|e| damaged(&e)),
                _ = tokio::time::sleep(Duration::from_millis(250)) => (self.changed)(),
            }
        }
    }

    pub async fn uninstall(&self, id: &str) -> Result<(), String> {
        let game = self.game(id)?;
        if self.running.lock().unwrap().iter().any(|r| r == id) {
            return Err("Das Spiel läuft noch. Beende es zuerst.".into());
        }
        let folder = game.folder.clone();
        blocking(move || {
            if folder.exists() {
                fs::remove_dir_all(&folder)
            } else if folder.parent().is_some_and(Path::exists) {
                Ok(())
            } else {
                // The drive is not connected, so the game is still there.
                Err(io::ErrorKind::NotFound.into())
            }
        })
        .await
        .map_err(|e| {
            let folder = game.folder.display();
            format!("Der Ordner „{folder}“ lässt sich nicht löschen: {e}")
        })?;
        self.change(|saved| saved.games.retain(|g| g.id != id))?;
        let _ = fs::remove_file(self.pictures.join(id));
        (self.changed)();
        Ok(())
    }

    /// Everything in the game's folder that could start it, best guess first.
    pub fn programs(&self, id: &str) -> Result<Vec<String>, String> {
        let game = self.game(id)?;
        Ok(programs::candidates(&game.folder, &game.title))
    }

    pub fn choose_program(&self, id: &str, program: &str) -> Result<(), String> {
        let game = self.game(id)?;
        if !self.programs(id)?.iter().any(|p| p == program) {
            return Err("Diese Datei gibt es nicht mehr.".into());
        }
        self.change(|saved| {
            for game in saved.games.iter_mut().filter(|g| g.id == id) {
                game.program = Some(program.into());
            }
        })?;
        self.take_icon(id, &game.folder, Some(program));
        (self.changed)();
        Ok(())
    }

    pub fn start(self: &Arc<Self>, id: &str) -> Result<(), String> {
        let game = self.game(id)?;
        let program = game
            .program
            .and_then(|p| inside(&game.folder, &p))
            .ok_or("Wähle zuerst, welche Datei das Spiel startet.")?;
        if !program.is_file() {
            return Err(format!(
                "„{}“ gibt es nicht mehr. Ist das Laufwerk verbunden?",
                program.display()
            ));
        }
        {
            let mut running = self.running.lock().unwrap();
            if running.iter().any(|r| r == id) {
                return Err("Das Spiel läuft schon.".into());
            }
            running.push(id.into());
        }
        let started = programs::start(&program);
        let (games, id) = (self.clone(), id.to_owned());
        let ended = move || {
            games.running.lock().unwrap().retain(|r| *r != id);
            (games.changed)();
        };
        match started {
            Ok(mut child) => {
                (self.changed)();
                std::thread::spawn(move || {
                    let _ = child.wait();
                    ended();
                });
                Ok(())
            }
            Err(e) => {
                ended();
                Err(format!("Das Spiel lässt sich nicht starten: {e}"))
            }
        }
    }

    /// The icon of the program, or else the cover.
    pub fn picture(&self, id: &str) -> Option<(&'static str, Vec<u8>)> {
        self.picture_version(id)?;
        let bytes = fs::read(self.pictures.join(id)).ok()?;
        let kind = match bytes.as_slice() {
            [0, 0, 1, 0, ..] => "image/x-icon",
            [0x89, b'P', ..] => "image/png",
            [b'R', b'I', b'F', b'F', ..] => "image/webp",
            _ => "image/jpeg",
        };
        Some((kind, bytes))
    }

    fn picture_version(&self, id: &str) -> Option<u64> {
        let path = inside(&self.pictures, id)?;
        let changed = fs::metadata(path).ok()?.modified().ok()?;
        let age = changed.duration_since(std::time::UNIX_EPOCH).ok()?;
        Some(age.as_millis() as u64)
    }

    async fn load_picture(&self, connection: &Connection, id: &str, address: &str) {
        let Ok(page) = connection.read::<serde_json::Value>(address).await else {
            return;
        };
        let Some(cover) = page["cover"].as_str() else {
            return;
        };
        if let Some(media) = connection.media(cover, None).await {
            self.keep_picture(id, &media.bytes);
        }
    }

    fn take_icon(&self, id: &str, folder: &Path, program: Option<&str>) {
        let program = program.and_then(|p| inside(folder, p));
        if let Some(icon) = program.and_then(|p| programs::icon(&p)) {
            self.keep_picture(id, &icon);
        }
    }

    fn keep_picture(&self, id: &str, bytes: &[u8]) {
        // Without it, the window draws one.
        let _ = fs::create_dir_all(&self.pictures)
            .and_then(|_| fs::write(self.pictures.join(id), bytes));
    }

    fn begin(&self, id: &str, status: Status, total: u64, there: u64) -> Arc<AtomicU64> {
        let done = Arc::new(AtomicU64::new(there));
        self.update(id, |job| {
            job.status = status;
            job.total = total;
            job.done = done.clone();
        });
        done
    }

    fn update(&self, id: &str, change: impl FnOnce(&mut Job)) {
        if let Some(job) = self.jobs.lock().unwrap().get_mut(id) {
            change(job);
        }
        (self.changed)();
    }

    fn game(&self, id: &str) -> Result<Installed, String> {
        let game = self.current().games.into_iter().find(|g| g.id == id);
        game.ok_or("Dieses Spiel ist nicht installiert.".into())
    }

    fn current(&self) -> Saved {
        self.saved.lock().unwrap().clone()
    }

    fn change(&self, change: impl FnOnce(&mut Saved)) -> Result<(), String> {
        let mut saved = self.saved.lock().unwrap();
        change(&mut saved);
        write_json(&self.file, &*saved).map_err(|_| NOT_SAVED.into())
    }
}

impl Job {
    fn new() -> Self {
        Self {
            status: Status::Waiting,
            error: None,
            done: Arc::default(),
            total: 0,
            stop: watch::channel(false).0,
        }
    }
}

/// Moves the finished game to its own folder, without ever touching one that is already there.
fn settle(game: &Path, games: &Path, title: &str) -> io::Result<PathBuf> {
    let name = match file_name(title) {
        name if name.is_empty() => "Spiel".into(),
        name => name,
    };
    let target = (1..)
        .map(|count| match count {
            1 => games.join(&name),
            _ => games.join(format!("{name} ({count})")),
        })
        .find(|path| fs::symlink_metadata(path).is_err())
        .expect("there is always a free name");
    // A virus scanner may still be looking at the new files.
    for _ in 0..20 {
        if fs::rename(game, &target).is_ok() {
            return Ok(target);
        }
        std::thread::sleep(Duration::from_millis(500));
    }
    fs::rename(game, &target).map(|_| target)
}

fn package_folder(workshop: &Path, index: usize) -> PathBuf {
    workshop.join("load").join(index.to_string())
}

fn size_of(path: &Path) -> u64 {
    fs::metadata(path).map_or(0, |m| m.len())
}

fn query(values: &[(&str, &str)]) -> String {
    form_urlencoded::Serializer::new(String::new())
        .extend_pairs(values)
        .finish()
}

fn check_space(folder: &Path, needed: u64) -> Result<(), String> {
    match fs4::available_space(folder) {
        Ok(free) if free < needed => Err(format!(
            "Auf dem Laufwerk ist zu wenig Platz: {} GB fehlen.",
            ((needed - free) as f64 / 1e9).ceil()
        )),
        // If the system does not tell, writing will show it.
        _ => Ok(()),
    }
}

fn not_written(error: &io::Error) -> String {
    match error.kind() {
        io::ErrorKind::StorageFull => "Auf dem Laufwerk ist kein Platz mehr.".into(),
        _ => format!("Archieve kann nicht in deinen Spieleordner schreiben: {error}"),
    }
}

fn damaged(error: &io::Error) -> String {
    match error.kind() {
        io::ErrorKind::StorageFull | io::ErrorKind::PermissionDenied => not_written(error),
        _ => format!("Das Spiel lässt sich nicht entpacken: {error}"),
    }
}

async fn blocking<T: Send + 'static>(
    work: impl FnOnce() -> io::Result<T> + Send + 'static,
) -> io::Result<T> {
    tokio::task::spawn_blocking(work)
        .await
        .unwrap_or_else(|e| Err(io::Error::other(e)))
}
