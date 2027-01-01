//! The games on this computer: downloading, unpacking, starting and removing them.

use std::{
    collections::{HashMap, HashSet},
    fs::{self, File},
    io::{self, Seek, SeekFrom, Write},
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering},
    },
    time::{Duration, Instant},
};

use reqwest::{StatusCode, header};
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
/// In a game's folder, says which game Archieve put there.
const MARKER: &str = ".archieve.json";
/// In the workshop, says that everything is unpacked and only has to move to its place.
const READY: &str = "ready";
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
    /// The games folder it was started in. It stays there, even if the user chooses another one.
    #[serde(default)]
    folder: PathBuf,
}

#[derive(Serialize, Deserialize)]
struct Ready {
    wanted: Option<String>,
    version: Option<String>,
    start_file: Option<String>,
    /// Where the game is about to move to, or has moved.
    #[serde(default)]
    target: Option<PathBuf>,
}

#[derive(Serialize, Deserialize)]
struct Marker {
    id: String,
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
        let mut saved: Saved = match fs::read(&file) {
            Ok(bytes) => serde_json::from_slice(&bytes).unwrap_or_else(|_| {
                let _ = fs::rename(&file, folder.join("games.json.damaged"));
                Saved::default()
            }),
            Err(_) => Saved::default(),
        };
        for wanted in &mut saved.pending {
            if wanted.folder.as_os_str().is_empty() {
                wanted.folder = saved.folder.clone().unwrap_or_default();
            }
        }
        // The ids and folders end up in paths that are written to and deleted.
        saved
            .games
            .retain(|game| valid_id(&game.id) && game.folder.is_absolute());
        saved
            .pending
            .retain(|wanted| valid_id(&wanted.id) && wanted.folder.is_absolute());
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
        if !folder.is_absolute() {
            return Err("Dieser Ordner lässt sich nicht verwenden.".into());
        }
        fs::create_dir_all(folder.join(WORKSHOP)).map_err(|_| {
            "In diesen Ordner kann Archieve nicht schreiben. Wähle einen anderen.".to_string()
        })?;
        self.change(|saved| saved.folder = Some(folder))
    }

    /// Notes that the game is wanted. `install` then does the work.
    pub fn prepare(&self, id: &str, title: &str, version: Option<String>) -> Result<(), String> {
        if !valid_id(id) {
            return Err("Dieses Spiel gibt es nicht.".into());
        }
        let Some(current) = self.folder() else {
            return Err("Wähle zuerst einen Ordner für deine Spiele.".into());
        };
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
        let noted = self.change(|saved| {
            // A retry goes on where the download already is.
            let earlier = saved.pending.iter().find(|w| w.id == id);
            let folder = earlier.map_or(current, |w| w.folder.clone());
            saved.pending.retain(|w| w.id != id);
            saved.pending.push(Wanted {
                id: id.into(),
                title: title.into(),
                version,
                folder,
            });
        });
        if noted.is_err() {
            self.jobs.lock().unwrap().remove(id);
        }
        noted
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
                // Cancelled before it even began.
                biased;
                _ = stop.wait_for(|stop| *stop) => None,
                turn = self.turn.lock() => Some(turn),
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
            Err(_) if *stop.borrow() => {
                let discard = self.discarding(id);
                let discarded = tokio::task::spawn_blocking(discard).await;
                match discarded.unwrap_or_else(|e| Err(e.to_string())) {
                    Ok(()) => self.forget(id),
                    Err(error) => self.failed(id, error),
                }
            }
            Err(error) => self.failed(id, error),
        }
        (self.changed)();
    }

    /// Stops an installation, or gives up one that failed. What was loaded so far is removed.
    pub fn cancel(&self, id: &str) {
        let failed = {
            let mut jobs = self.jobs.lock().unwrap();
            let Some(job) = jobs.get_mut(id) else { return };
            job.stop.send_replace(true);
            let failed = job.status == Status::Failed;
            // No retry may begin while its files are being removed.
            if failed {
                job.status = Status::Waiting;
            }
            failed
        };
        // Otherwise `install` cleans up as soon as it has stopped.
        if failed {
            (self.changed)();
            match self.discarding(id)() {
                Ok(()) => {
                    self.forget(id);
                    (self.changed)();
                }
                Err(error) => self.failed(id, error),
            }
        }
    }

    fn forget(&self, id: &str) {
        let _ = self.change(|saved| saved.pending.retain(|w| w.id != id));
        let _ = fs::remove_file(self.pictures.join(id));
        self.jobs.lock().unwrap().remove(id);
    }

    fn failed(&self, id: &str, error: String) {
        self.update(id, |job| {
            job.status = Status::Failed;
            job.error = Some(error);
        });
    }

    /// Removes everything of an installation that is given up, away from the locks.
    fn discarding(&self, id: &str) -> impl FnOnce() -> Result<(), String> + Send + use<> {
        let wanted = self.current().pending.into_iter().find(|w| w.id == id);
        let protected = self.protected(id);
        let id = id.to_owned();
        move || {
            let Some(wanted) = wanted else { return Ok(()) };
            delete_settled(&wanted.folder, &protected, &id)?;
            // If the drive is gone, there is nothing that could be done.
            let _ = remove(&wanted.folder.join(WORKSHOP).join(&id));
            Ok(())
        }
    }

    /// Folders that must survive when the game is deleted.
    fn protected(&self, id: &str) -> Vec<PathBuf> {
        let saved = self.current();
        let games = saved.games.into_iter().filter(|g| g.id != id);
        (saved.folder.into_iter())
            .chain(games.map(|g| g.folder))
            .chain(saved.pending.into_iter().map(|w| w.folder))
            .collect()
    }

    async fn work(
        &self,
        connection: &Connection,
        id: &str,
        stop: &mut watch::Receiver<bool>,
    ) -> Result<(), String> {
        let wanted = self.current().pending.into_iter().find(|w| w.id == id);
        let wanted = wanted.ok_or(INTERRUPTED)?;
        let games = wanted.folder.clone();
        let workshop = games.join(WORKSHOP).join(id);
        let game = workshop.join("game");

        // An earlier attempt may have got as far as moving the game to its place.
        let ready = read_ready(&workshop).filter(|ready| ready.wanted == wanted.version);
        let settled = ready
            .as_ref()
            .filter(|_| !game.is_dir())
            .and_then(|ready| ready.target.clone())
            .filter(|target| is_settled(target, &games, id));
        let ready = match ready {
            Some(ready) if settled.is_some() || game.is_dir() => ready,
            _ => {
                // Something else is wanted now, so what already moved has to go.
                let (folder, protected, owner) = (games.clone(), self.protected(id), id.to_owned());
                tokio::task::spawn_blocking(move || delete_settled(&folder, &protected, &owner))
                    .await
                    .map_err(|e| e.to_string())??;
                let _ = fs::remove_file(workshop.join(READY));
                let loaded = tokio::select! {
                    loaded = self.load_packages(connection, &wanted, &workshop) => loaded,
                    _ = stop.wait_for(|stop| *stop) => Err(STOPPED.into()),
                };
                let (version, start_file, packages) = loaded?;
                self.unpack_packages(id, packages, &workshop, &game, stop.clone())
                    .await?;
                let ready = Ready {
                    wanted: wanted.version.clone(),
                    version,
                    start_file,
                    target: None,
                };
                write_json(&workshop.join(READY), &ready).map_err(|e| not_written(&e))?;
                ready
            }
        };
        if *stop.borrow() {
            return Err(STOPPED.into());
        }

        let (title, game_id) = (wanted.title.clone(), id.to_owned());
        let version = ready.version.clone();
        let (folder, program) = blocking(move || {
            let mut ready = ready;
            let folder = match settled {
                Some(folder) => folder,
                None => settle(&games, &title, &game_id, &mut ready)?,
            };
            let program = ready
                .start_file
                .and_then(|p| relative(&folder, &p))
                .or_else(|| programs::obvious(&programs::candidates(&folder, &title), &title));
            Ok((folder, program))
        })
        .await
        .map_err(|e| not_written(&e))?;
        self.change(|saved| {
            saved.pending.retain(|w| w.id != id);
            saved.games.retain(|g| g.id != id);
            saved.games.push(Installed {
                id: id.into(),
                title: wanted.title,
                version,
                folder: folder.clone(),
                program: program.clone(),
            });
        })?;
        // Only now, so that nothing is loaded again if saving failed.
        let _ = blocking(move || remove(&workshop)).await;
        self.take_icon(id, &folder, program.as_deref());
        Ok(())
    }

    /// Loads everything that is not there yet, and returns the version, the file that starts
    /// it according to the server, and the packages.
    async fn load_packages(
        &self,
        connection: &Connection,
        wanted: &Wanted,
        workshop: &Path,
    ) -> Result<(Option<String>, Option<String>, Vec<Package>), String> {
        let address = format!("/api/games/{}", wanted.id);
        let start_file = self.load_page(connection, &wanted.id, &address).await;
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
                remove(workshop).map_err(|e| not_written(&e))?;
            }
            write_json(&plan, &packages).map_err(|e| not_written(&e))?;
        }

        const WRONG_NAMES: &str = "Der Server nennt ungültige Dateinamen.";
        let mut files = Vec::new();
        for (index, package) in packages.iter().enumerate() {
            let folder = package_folder(workshop, index);
            let targets: Option<Vec<PathBuf>> = package
                .files
                .iter()
                .map(|file| inside(&folder, &file.path))
                .collect();
            let targets = targets.ok_or(WRONG_NAMES)?;
            // There, both would be the same file.
            if cfg!(any(windows, target_os = "macos")) && clash(&targets) {
                return Err(WRONG_NAMES.into());
            }
            for (file, target) in package.files.iter().zip(targets) {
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
        Ok((version.version, start_file, packages))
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
        // Not opened for appending, as Windows would not let it be truncated then.
        let mut output = File::options()
            .write(true)
            .create(true)
            .truncate(false)
            .open(target)
            .map_err(|e| not_written(&e))?;
        let mut size = size_of(target);
        // More than there is to load cannot be a piece of it.
        if size > file.size {
            start_over(&mut output).map_err(|e| not_written(&e))?;
            done.fetch_sub(file.size, Ordering::Relaxed);
            size = 0;
        }
        output
            .seek(SeekFrom::Start(size))
            .map_err(|e| not_written(&e))?;
        let tag = format!("\"{}\"", file.version);
        let mut restarted = false;
        let mut failures = 0;
        let mut shown = Instant::now();
        while size != file.size {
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
            let answered = response.headers().get(header::ETAG);
            if answered.is_some_and(|answered| answered.as_bytes() != tag.as_bytes()) {
                return Err(CHANGED.into());
            }
            if size > 0 && response.status() != StatusCode::PARTIAL_CONTENT {
                // Without a piece of the same version, both halves would not fit together.
                if answered.is_none() {
                    return Err(CHANGED.into());
                }
                // The same file, but from the start.
                start_over(&mut output).map_err(|e| not_written(&e))?;
                done.fetch_sub(size, Ordering::Relaxed);
                size = 0;
                restarted = true;
            }
            while let Ok(Some(bytes)) = response.chunk().await {
                if bytes.len() as u64 > file.size - size {
                    return Err(CHANGED.into());
                }
                output.write_all(&bytes).map_err(|e| not_written(&e))?;
                size += bytes.len() as u64;
                done.fetch_add(bytes.len() as u64, Ordering::Relaxed);
                // Otherwise a connection that always breaks would be tried forever.
                if !restarted {
                    failures = 0;
                }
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
                remove(&game)?;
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
        let (folder, protected, owner) = (game.folder, self.protected(id), id.to_owned());
        tokio::task::spawn_blocking(move || delete(&folder, &protected, &owner))
            .await
            .map_err(|e| format!("Das Spiel lässt sich nicht löschen: {e}"))??;
        self.change(|saved| saved.games.retain(|g| g.id != id))?;
        let _ = fs::remove_file(self.pictures.join(id));
        (self.changed)();
        Ok(())
    }

    /// Everything in the game's folder that could start it, best guess first.
    pub fn programs(&self, id: &str) -> Result<Vec<String>, String> {
        let game = self.game(id)?;
        let mut found = programs::candidates(&game.folder, &game.title);
        // The server may have named a file that would not be found here.
        if let Some(program) = game.program
            && !found.contains(&program)
            && startable(&game.folder, &program).is_some()
        {
            found.insert(0, program);
        }
        Ok(found)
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
        let chosen = game
            .program
            .ok_or("Wähle zuerst, welche Datei das Spiel startet.")?;
        let program = startable(&game.folder, &chosen).ok_or_else(|| {
            let missing = game.folder.join(&chosen);
            format!(
                "„{}“ gibt es nicht mehr. Ist das Laufwerk verbunden?",
                missing.display()
            )
        })?;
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
            Ok(wait) => {
                (self.changed)();
                std::thread::spawn(move || {
                    wait();
                    ended();
                });
                Ok(())
            }
            Err(e) => {
                ended();
                Err(start_failed(&e))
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

    /// Keeps the cover, and returns the file that starts the game, if the server knows it.
    async fn load_page(&self, connection: &Connection, id: &str, address: &str) -> Option<String> {
        let page = connection.read::<serde_json::Value>(address).await.ok()?;
        if let Some(cover) = page["cover"].as_str()
            && let Some(media) = connection.media(cover, None).await
        {
            self.keep_picture(id, &media.bytes);
        }
        Some(page["startFiles"][SYSTEM].as_str()?.to_owned())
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

/// Ids come from the server or from the settings, and become names of files and folders.
fn valid_id(id: &str) -> bool {
    !id.is_empty() && id.chars().all(|c| c.is_ascii_hexdigit() || c == '-')
}

/// Whether two of the paths are the same where case does not matter.
fn clash(paths: &[PathBuf]) -> bool {
    let mut seen = HashSet::new();
    !paths
        .iter()
        .all(|path| seen.insert(path.to_string_lossy().to_lowercase()))
}

/// Moves the finished game to its own folder, without ever touching one that is already there.
/// Where to is noted first, so that a later attempt finds it again.
fn settle(games: &Path, title: &str, id: &str, ready: &mut Ready) -> io::Result<PathBuf> {
    let workshop = games.join(WORKSHOP).join(id);
    let game = workshop.join("game");
    // The archive may bring its own file of that name.
    let marker = game.join(MARKER);
    match fs::symlink_metadata(&marker) {
        Ok(found) if found.is_dir() => remove(&marker)?,
        Ok(_) => fs::remove_file(&marker)?,
        Err(_) => {}
    }
    write_json(&marker, &Marker { id: id.into() })?;

    let noted = ready.target.take();
    let target = noted
        .filter(|target| target.parent() == Some(games) && is_free(target))
        .unwrap_or_else(|| free_folder(games, title));
    ready.target = Some(target.clone());
    write_json(&workshop.join(READY), ready)?;
    // A virus scanner may still be looking at the new files.
    for _ in 0..20 {
        if fs::rename(&game, &target).is_ok() {
            return Ok(target);
        }
        std::thread::sleep(Duration::from_millis(500));
    }
    fs::rename(&game, &target).map(|_| target)
}

fn is_free(path: &Path) -> bool {
    fs::symlink_metadata(path).is_err()
}

fn free_folder(games: &Path, title: &str) -> PathBuf {
    // A longer name would not be allowed.
    let short: String = title.chars().take(80).collect();
    let name = match file_name(&short) {
        name if name.is_empty() => "Spiel".into(),
        name => name,
    };
    (1..)
        .map(|count| match count {
            1 => games.join(&name),
            _ => games.join(format!("{name} ({count})")),
        })
        .find(|path| is_free(path))
        .expect("there is always a free name")
}

fn read_ready(workshop: &Path) -> Option<Ready> {
    serde_json::from_slice(&fs::read(workshop.join(READY)).ok()?).ok()
}

/// Whether this is the folder the game has moved to. Only the noted one counts, as a copy
/// that the user made carries the same marker.
fn is_settled(target: &Path, games: &Path, id: &str) -> bool {
    target.parent() == Some(games)
        && fs::symlink_metadata(target).is_ok_and(|found| found.is_dir())
        && owner(target).as_deref() == Some(id)
}

/// Removes a game that moved to its place but was never noted as installed.
fn delete_settled(games: &Path, protected: &[PathBuf], id: &str) -> Result<(), String> {
    let workshop = games.join(WORKSHOP).join(id);
    if workshop.join("game").is_dir() {
        return Ok(());
    }
    match read_ready(&workshop).and_then(|ready| ready.target) {
        Some(target) if is_settled(&target, games, id) => delete(&target, protected, id),
        _ => Ok(()),
    }
}

/// Which game Archieve put into the folder.
fn owner(folder: &Path) -> Option<String> {
    let marker = folder.join(MARKER);
    if !fs::symlink_metadata(&marker).ok()?.is_file() {
        return None;
    }
    let marker: Marker = serde_json::from_slice(&fs::read(marker).ok()?).ok()?;
    Some(marker.id)
}

/// Removes the folder of a game, and nothing else.
fn delete(folder: &Path, protected: &[PathBuf], id: &str) -> Result<(), String> {
    let shown = folder.display();
    let failed = |e: io::Error| format!("Der Ordner „{shown}“ lässt sich nicht löschen: {e}");
    let foreign = || {
        format!(
            "Der Ordner „{shown}“ ist nicht der, den Archieve angelegt hat. Es wurde nichts gelöscht."
        )
    };
    let parent = folder
        .parent()
        .ok_or_else(|| failed(io::ErrorKind::InvalidInput.into()))?;
    let workshop = parent.join(WORKSHOP);
    let removed = workshop.join(format!("{id}-removed"));
    let real = |path: &Path| fs::symlink_metadata(path).is_ok_and(|found| found.is_dir());
    // Left by an earlier attempt. The marker may be among what is gone already.
    let leftover = real(&workshop)
        && real(&removed)
        && (is_free(&removed.join(MARKER)) || owner(&removed).as_deref() == Some(id));
    if leftover {
        remove(&removed).map_err(failed)?;
    }
    let found = match fs::symlink_metadata(folder) {
        Ok(found) => found,
        // If even the parent is gone, the drive is not connected, and the game is still there.
        Err(e) if e.kind() == io::ErrorKind::NotFound && parent.is_dir() => return Ok(()),
        Err(e) => return Err(failed(e)),
    };
    if !found.is_dir() || owner(folder).as_deref() != Some(id) {
        return Err(foreign());
    }
    // Never a folder that holds other games, whatever the settings say.
    let resolved = fs::canonicalize(folder).map_err(failed)?;
    let holds_others = protected.iter().any(|other| match fs::canonicalize(other) {
        Ok(other) => other.starts_with(&resolved),
        // Missing, or on a drive that is not connected right now.
        Err(_) => other.starts_with(folder),
    });
    // Something foreign is in the way.
    let blocked = (!is_free(&workshop) && !real(&workshop)) || !is_free(&removed);
    if holds_others || blocked {
        return Err(foreign());
    }
    fs::create_dir_all(&workshop).map_err(failed)?;
    // Fails as a whole while a file is in use, so there is never half a game.
    fs::rename(folder, &removed).map_err(|e| {
        format!("Der Ordner „{shown}“ lässt sich nicht löschen. Läuft das Spiel noch? ({e})")
    })?;
    remove(&removed).map_err(failed)
}

/// Like `remove_dir_all`, but also removes what Windows protects against writing.
fn remove(folder: &Path) -> io::Result<()> {
    let result = fs::remove_dir_all(folder);
    #[cfg(windows)]
    if matches!(&result, Err(e) if e.kind() == io::ErrorKind::PermissionDenied) {
        allow_removal(folder);
        return fs::remove_dir_all(folder);
    }
    result
}

/// Links are not followed.
#[cfg(windows)]
// This runs on Windows only, where it does not make anything writable for others.
#[allow(clippy::permissions_set_readonly_false)]
fn allow_removal(path: &Path) {
    let Ok(found) = fs::symlink_metadata(path) else {
        return;
    };
    if found.is_symlink() {
        return;
    }
    if found.is_dir() {
        for entry in fs::read_dir(path).into_iter().flatten().flatten() {
            allow_removal(&entry.path());
        }
    }
    let mut permissions = found.permissions();
    if permissions.readonly() {
        permissions.set_readonly(false);
        let _ = fs::set_permissions(path, permissions);
    }
}

/// The file in the game's folder, if it is really there and no link leads elsewhere.
fn program_file(folder: &Path, program: &str) -> Option<PathBuf> {
    let path = inside(folder, program)?;
    let real = fs::canonicalize(&path).ok()?;
    (real.starts_with(fs::canonicalize(folder).ok()?) && real.is_file()).then_some(path)
}

/// Like `program_file`, but Windows only starts programs.
fn startable(folder: &Path, program: &str) -> Option<PathBuf> {
    program_file(folder, program).filter(|path| {
        !cfg!(windows)
            || path
                .extension()
                .is_some_and(|e| e.eq_ignore_ascii_case("exe"))
    })
}

/// The server's start file in the same form as the ones found here, if it can be used.
fn relative(folder: &Path, program: &str) -> Option<String> {
    let path = startable(folder, program)?;
    let parts = path.strip_prefix(folder).ok()?.iter();
    let parts: Option<Vec<&str>> = parts.map(|part| part.to_str()).collect();
    Some(parts?.join("/"))
}

fn start_failed(error: &io::Error) -> String {
    // Windows asked for administrator rights, and the user said no.
    const CANCELLED: i32 = 1223;
    match error.raw_os_error() {
        Some(CANCELLED) => "Ohne deine Erlaubnis kann Windows das Spiel nicht starten.".into(),
        _ => format!("Das Spiel lässt sich nicht starten: {error}"),
    }
}

fn start_over(file: &mut File) -> io::Result<()> {
    file.set_len(0)?;
    file.rewind()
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{connection::tests::serve, unpack::tests::zip};
    use std::sync::atomic::AtomicU32;

    const ID: &str = "a1";
    const SEVEN_ZIP: &[u8] = include_bytes!("../tests/two-files.7z");

    /// Name, whether it is an archive, and its files.
    type Served = (String, bool, Vec<(String, Vec<u8>)>);

    /// What the server has, and what was asked of it.
    #[derive(Default)]
    struct Remote {
        packages: Vec<Served>,
        start_file: Option<String>,
        /// The next file is only sent up to here, then the connection closes.
        break_at: Option<usize>,
        /// Replaces the first file when the connection breaks.
        change_to: Option<Vec<u8>>,
        /// After a break, files are answered with this status.
        then: Option<u16>,
        broken: bool,
        /// The path of each file that was asked for, and the Range.
        asked: Vec<(String, Option<String>)>,
    }

    fn version(bytes: &[u8]) -> String {
        let sum: u64 = bytes.iter().map(|b| *b as u64).sum();
        format!("{}-{sum}", bytes.len())
    }

    fn answer(status: &str, headers: &str, body: &[u8], send: usize) -> Vec<u8> {
        let mut answer = format!(
            "HTTP/1.1 {status}\r\n{headers}Content-Length: {}\r\nConnection: close\r\n\r\n",
            body.len()
        )
        .into_bytes();
        answer.extend(&body[..send.min(body.len())]);
        answer
    }

    fn json(value: serde_json::Value) -> Vec<u8> {
        let body = value.to_string().into_bytes();
        answer(
            "200 OK",
            "Content-Type: application/json\r\n",
            &body,
            usize::MAX,
        )
    }

    fn respond(remote: &Mutex<Remote>, request: &str) -> Vec<u8> {
        let mut remote = remote.lock().unwrap();
        let address = request.split(' ').nth(1).unwrap();
        let (path, query) = address.split_once('?').unwrap_or((address, ""));
        let query: HashMap<String, String> = form_urlencoded::parse(query.as_bytes())
            .into_owned()
            .collect();
        let header = |name: &str| {
            request.lines().find_map(|line| {
                let (key, value) = line.split_once(": ")?;
                key.eq_ignore_ascii_case(name).then(|| value.to_owned())
            })
        };
        if path == "/api/status" {
            return json(serde_json::json!({ "setupRequired": false }));
        }
        if path.ends_with("/versions") {
            let names: Vec<_> = remote.packages.iter().map(|p| p.0.clone()).collect();
            let packages: Vec<_> = remote
                .packages
                .iter()
                .map(|p| serde_json::json!({ "name": p.0, "isArchive": p.1 }))
                .collect();
            return json(serde_json::json!({
                "versions": [{ "version": "1.0", "system": SYSTEM, "isNewest": true, "packages": names }],
                "packages": packages,
            }));
        }
        let package = |remote: &Remote| {
            let name = &query["package"];
            remote.packages.iter().position(|p| &p.0 == name).unwrap()
        };
        if path.ends_with("/files") {
            let files: Vec<_> = remote.packages[package(&remote)]
                .2
                .iter()
                .map(|(path, bytes)| {
                    serde_json::json!({ "path": path, "size": bytes.len(), "version": version(bytes) })
                })
                .collect();
            return json(serde_json::json!({ "files": files }));
        }
        if !path.ends_with("/file") {
            return match &remote.start_file {
                Some(file) => json(serde_json::json!({ "startFiles": { SYSTEM: file } })),
                // An older server.
                None => json(serde_json::json!({})),
            };
        }
        let range = header("range");
        remote.asked.push((query["path"].clone(), range.clone()));
        if remote.broken
            && let Some(status) = remote.then
        {
            return answer(&format!("{status} Nein"), "", b"", 0);
        }
        let index = package(&remote);
        let bytes = remote.packages[index]
            .2
            .iter()
            .find(|f| f.0 == query["path"])
            .unwrap()
            .1
            .clone();
        let tag = format!("\"{}\"", version(&bytes));
        let begin = range
            .filter(|_| header("if-range").as_ref() == Some(&tag))
            .and_then(|r| r.strip_prefix("bytes=")?.strip_suffix('-')?.parse().ok());
        let headers = format!("ETag: {tag}\r\n");
        let send = remote.break_at.take();
        if send.is_some() {
            remote.broken = true;
            if let Some(next) = remote.change_to.take() {
                remote.packages[index].2[0].1 = next;
            }
        }
        let send = send.unwrap_or(usize::MAX);
        match begin {
            Some(begin) => {
                let all = bytes.len();
                let headers = format!(
                    "{headers}Content-Range: bytes {begin}-{}/{all}\r\n",
                    all - 1
                );
                answer("206 Partial Content", &headers, &bytes[begin..], send)
            }
            None => answer("200 OK", &headers, &bytes, send),
        }
    }

    struct Setup {
        root: PathBuf,
        folder: PathBuf,
        remote: Arc<Mutex<Remote>>,
        connection: Connection,
        games: Arc<Games>,
    }

    impl Setup {
        async fn new() -> Self {
            static COUNT: AtomicU32 = AtomicU32::new(0);
            let count = COUNT.fetch_add(1, Ordering::Relaxed);
            let root =
                std::env::temp_dir().join(format!("archieve-games-{}-{count}", std::process::id()));
            let _ = fs::remove_dir_all(&root);
            fs::create_dir_all(&root).unwrap();
            let folder = root.join("games");
            let remote = Arc::new(Mutex::new(Remote::default()));
            let shared = remote.clone();
            let address = serve(move |request| respond(&shared, request)).await;
            let connection = Connection::load(root.join("data/connection.json"));
            connection.connect(&address).await.unwrap();
            let games = Arc::new(Games::load(&root.join("data"), || {}));
            games.set_folder(folder.clone()).unwrap();
            Self {
                root,
                folder,
                remote,
                connection,
                games,
            }
        }

        fn package(&self, name: &str, is_archive: bool, files: &[(&str, &[u8])]) {
            let files = files
                .iter()
                .map(|(path, bytes)| (path.to_string(), bytes.to_vec()))
                .collect();
            let mut remote = self.remote.lock().unwrap();
            remote.packages.push((name.into(), is_archive, files));
        }

        async fn install(&self, id: &str, title: &str) {
            self.games.prepare(id, title, None).unwrap();
            self.games.install(&self.connection, id).await;
        }

        fn shown(&self, id: &str) -> Option<Shown> {
            self.games.overview().games.into_iter().find(|g| g.id == id)
        }

        fn assert_ready(&self, id: &str) {
            let shown = self.shown(id).unwrap();
            assert_eq!(
                (shown.status, shown.error),
                (Status::Ready, None),
                "not installed"
            );
        }

        fn error(&self) -> String {
            let shown = self.shown(ID).unwrap();
            assert_eq!(shown.status, Status::Failed);
            shown.error.unwrap()
        }

        fn read(&self, path: &str) -> String {
            fs::read_to_string(self.folder.join(path)).unwrap()
        }

        fn asked(&self) -> Vec<(String, Option<String>)> {
            std::mem::take(&mut self.remote.lock().unwrap().asked)
        }

        fn workshop(&self) -> PathBuf {
            self.folder.join(WORKSHOP).join(ID)
        }

        fn restart(&mut self) {
            self.games = Arc::new(Games::load(&self.root.join("data"), || {}));
        }
    }

    /// Long enough to be cut in the middle.
    fn long() -> Vec<u8> {
        (0..100_000u32).map(|i| (i % 251) as u8).collect()
    }

    #[tokio::test]
    async fn a_zip_archive_is_installed() {
        let setup = Setup::new().await;
        let archive = zip(&[("a.txt", b"eins"), ("b/c.txt", b"zwei")]);
        setup.package("v1", true, &[("v1.zip", &archive)]);
        setup.install(ID, "Spiel: Eins").await;
        setup.assert_ready(ID);
        assert_eq!(setup.read("Spiel_ Eins/b/c.txt"), "zwei");
        assert_eq!(setup.shown(ID).unwrap().version.unwrap(), "1.0");
        assert_eq!(owner(&setup.folder.join("Spiel_ Eins")).unwrap(), ID);
        assert!(!setup.workshop().exists());
    }

    #[tokio::test]
    async fn a_seven_zip_archive_is_installed() {
        let setup = Setup::new().await;
        setup.package("v1", true, &[("v1.7z", SEVEN_ZIP)]);
        setup.install(ID, "Sieben").await;
        setup.assert_ready(ID);
        assert_eq!(setup.read("Sieben/b/c.txt"), "zwei\n");
    }

    #[tokio::test]
    async fn an_unpacked_package_keeps_its_subfolders() {
        let setup = Setup::new().await;
        setup.package(
            "v1",
            false,
            &[
                ("a.txt", b"eins"),
                ("data/maps/b.map", b"zwei"),
                ("leer", b""),
                (MARKER, b"fremd"),
            ],
        );
        setup.install(ID, "Ordner").await;
        setup.assert_ready(ID);
        assert_eq!(setup.read("Ordner/data/maps/b.map"), "zwei");
        assert_eq!(setup.read("Ordner/leer"), "");
        assert_eq!(owner(&setup.folder.join("Ordner")).unwrap(), ID);
    }

    #[tokio::test]
    async fn later_packages_overwrite_earlier_ones() {
        let setup = Setup::new().await;
        let base = zip(&[("a.txt", b"alt"), ("b.txt", b"bleibt")]);
        setup.package("base", true, &[("base.zip", &base)]);
        setup.package("update", false, &[("a.txt", b"neu")]);
        setup.install(ID, "Kette").await;
        setup.assert_ready(ID);
        assert_eq!(setup.read("Kette/a.txt"), "neu");
        assert_eq!(setup.read("Kette/b.txt"), "bleibt");
    }

    #[tokio::test]
    async fn a_broken_connection_goes_on_where_it_stopped() {
        let setup = Setup::new().await;
        setup.package("v1", false, &[("a.bin", &long())]);
        setup.remote.lock().unwrap().break_at = Some(30_000);
        setup.install(ID, "Bruch").await;
        setup.assert_ready(ID);
        let asked = setup.asked();
        assert_eq!(asked.len(), 2);
        assert_eq!(asked[1].1.as_deref(), Some("bytes=30000-"));
        assert_eq!(fs::read(setup.folder.join("Bruch/a.bin")).unwrap(), long());
    }

    #[tokio::test]
    async fn a_download_goes_on_after_a_restart_in_its_old_folder() {
        let mut setup = Setup::new().await;
        setup.package("v1", false, &[("a.bin", &long())]);
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.break_at = Some(30_000);
            remote.then = Some(404);
        }
        setup.install(ID, "Neustart").await;
        setup.error();
        setup.asked();

        setup.restart();
        assert_eq!(setup.error(), INTERRUPTED);
        setup.games.set_folder(setup.root.join("other")).unwrap();
        setup.remote.lock().unwrap().then = None;
        setup.install(ID, "Neustart").await;
        setup.assert_ready(ID);
        assert_eq!(setup.asked()[0].1.as_deref(), Some("bytes=30000-"));
        assert_eq!(
            fs::read(setup.folder.join("Neustart/a.bin")).unwrap(),
            long()
        );
        assert!(!setup.workshop().exists());
    }

    #[tokio::test]
    async fn a_file_that_grew_too_long_is_loaded_again() {
        let setup = Setup::new().await;
        setup.package("v1", false, &[("a.bin", &long())]);
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.break_at = Some(10);
            remote.then = Some(404);
        }
        setup.install(ID, "Lang").await;
        setup.error();
        let part = setup.workshop().join("load/0/a.bin");
        fs::write(part, vec![1; 200_000]).unwrap();
        setup.remote.lock().unwrap().then = None;
        setup.asked();
        setup.install(ID, "Lang").await;
        setup.assert_ready(ID);
        assert_eq!(setup.asked(), [("a.bin".into(), None)]);
        assert_eq!(fs::read(setup.folder.join("Lang/a.bin")).unwrap(), long());
    }

    #[tokio::test]
    async fn a_file_that_changes_on_the_server_is_noticed() {
        let setup = Setup::new().await;
        setup.package("v1", false, &[("a.bin", &long())]);
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.break_at = Some(30_000);
            remote.change_to = Some(vec![7; 50_000]);
        }
        setup.install(ID, "Anders").await;
        assert_eq!(setup.error(), CHANGED);
        assert!(!setup.folder.join("Anders").exists());
        setup.install(ID, "Anders").await;
        setup.assert_ready(ID);
        assert_eq!(
            fs::read(setup.folder.join("Anders/a.bin")).unwrap(),
            vec![7; 50_000]
        );
    }

    #[tokio::test]
    async fn evil_paths_of_the_server_write_nothing() {
        for path in ["../x", "C:/x", "a/.. /b", "nul.txt"] {
            let setup = Setup::new().await;
            setup.package("v1", false, &[("ok", b"x"), (path, b"boese")]);
            setup.install(ID, "Boese").await;
            assert!(setup.error().contains("ungültige Dateinamen"), "{path}");
            assert!(setup.asked().is_empty());
            assert!(!setup.folder.join("Boese").exists());
            assert!(!setup.workshop().join("load").exists());
        }
    }

    #[tokio::test]
    async fn evil_entries_of_an_archive_stay_inside() {
        let setup = Setup::new().await;
        let archive = zip(&[("a", b"x"), ("../../../boese.txt", b"x")]);
        setup.package("v1", true, &[("v1.zip", &archive)]);
        setup.install(ID, "Boese").await;
        assert!(setup.error().contains("entpacken"));
        assert!(!setup.folder.join("boese.txt").exists());
        assert!(!setup.folder.join(WORKSHOP).join("boese.txt").exists());
        assert!(!setup.root.join("boese.txt").exists());
        assert!(!setup.folder.join("Boese").exists());
    }

    #[tokio::test]
    async fn cancelling_removes_the_workshop() {
        let setup = Setup::new().await;
        setup.package("v1", false, &[("a.bin", &long())]);
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.break_at = Some(30_000);
            remote.then = Some(503);
        }
        // While it is loading.
        setup.games.prepare(ID, "Weg", None).unwrap();
        tokio::join!(setup.games.install(&setup.connection, ID), async {
            while setup.shown(ID).is_none_or(|g| g.done == 0) {
                tokio::time::sleep(Duration::from_millis(10)).await;
            }
            setup.games.cancel(ID);
        });
        assert!(setup.shown(ID).is_none());
        assert!(!setup.workshop().exists());

        // After it failed, and with another games folder by then.
        setup.remote.lock().unwrap().then = Some(404);
        setup.install(ID, "Weg").await;
        setup.error();
        assert!(setup.workshop().exists());
        setup.games.set_folder(setup.root.join("other")).unwrap();
        setup.games.cancel(ID);
        assert!(setup.shown(ID).is_none());
        assert!(!setup.workshop().exists());
    }

    #[tokio::test]
    async fn what_is_unpacked_is_not_loaded_again() {
        let mut setup = Setup::new().await;
        setup.package("v1", false, &[("a.txt", b"eins")]);
        setup.games.prepare(ID, "Fertig", None).unwrap();
        // Saving fails after the game was moved to its place.
        let draft = setup.root.join("data/games.tmp");
        fs::create_dir(&draft).unwrap();
        setup.games.install(&setup.connection, ID).await;
        assert!(setup.workshop().join(READY).exists());
        fs::remove_dir(&draft).unwrap();
        setup.asked();

        setup.restart();
        setup.install(ID, "Fertig").await;
        setup.assert_ready(ID);
        assert_eq!(setup.shown(ID).unwrap().version.unwrap(), "1.0");
        assert!(setup.asked().is_empty());
        assert!(!setup.folder.join("Fertig (2)").exists());
        assert!(!setup.workshop().exists());

        // Moving it to its place failed.
        fs::create_dir_all(setup.workshop()).unwrap();
        fs::rename(setup.folder.join("Fertig"), setup.workshop().join("game")).unwrap();
        let ready = Ready {
            wanted: None,
            version: Some("0.9".into()),
            start_file: None,
            target: None,
        };
        write_json(&setup.workshop().join(READY), &ready).unwrap();
        setup.games.change(|saved| saved.games.clear()).unwrap();
        setup.install(ID, "Fertig").await;
        setup.assert_ready(ID);
        assert_eq!(setup.shown(ID).unwrap().version.unwrap(), "0.9");
        assert_eq!(setup.read("Fertig/a.txt"), "eins");
        assert!(setup.asked().is_empty());
    }

    /// A game that moved to its place, but could not be noted as installed. Next to it lies
    /// a copy that the user made, with the same marker.
    async fn unsaved_with_a_copy() -> Setup {
        let mut setup = Setup::new().await;
        setup.package("v1", false, &[("a.txt", b"eins")]);
        setup.games.prepare(ID, "Fertig", None).unwrap();
        let draft = setup.root.join("data/games.tmp");
        fs::create_dir(&draft).unwrap();
        setup.games.install(&setup.connection, ID).await;
        fs::remove_dir(&draft).unwrap();
        let copy = setup.folder.join("Aaa");
        fs::create_dir(&copy).unwrap();
        fs::copy(setup.folder.join("Fertig").join(MARKER), copy.join(MARKER)).unwrap();
        fs::write(copy.join("mein.txt"), "meins").unwrap();
        setup.asked();
        setup.restart();
        setup
    }

    #[tokio::test]
    async fn only_the_noted_folder_is_taken_up_again() {
        let setup = unsaved_with_a_copy().await;
        setup.install(ID, "Fertig").await;
        setup.assert_ready(ID);
        assert!(setup.asked().is_empty());
        let folder = setup.games.game(ID).unwrap().folder;
        assert_eq!(folder, setup.folder.join("Fertig"));
        assert_eq!(setup.read("Aaa/mein.txt"), "meins");

        // Renamed by the user, so it is loaded again, and the copy is not taken for it.
        let setup = unsaved_with_a_copy().await;
        fs::rename(setup.folder.join("Fertig"), setup.folder.join("Anders")).unwrap();
        setup.install(ID, "Fertig").await;
        setup.assert_ready(ID);
        assert_eq!(setup.asked().len(), 1);
        assert_eq!(
            setup.games.game(ID).unwrap().folder,
            setup.folder.join("Fertig")
        );
        assert_eq!(setup.read("Aaa/mein.txt"), "meins");
        assert_eq!(setup.read("Anders/a.txt"), "eins");
    }

    #[tokio::test]
    async fn giving_up_leaves_no_settled_game_behind() {
        let setup = unsaved_with_a_copy().await;
        setup.games.cancel(ID);
        assert!(setup.shown(ID).is_none());
        assert!(!setup.folder.join("Fertig").exists());
        assert!(!setup.workshop().exists());
        assert_eq!(setup.read("Aaa/mein.txt"), "meins");
    }

    #[tokio::test]
    async fn a_target_taken_in_the_meantime_is_left_alone() {
        let setup = unsaved_with_a_copy().await;
        let game = setup.workshop().join("game");
        fs::rename(setup.folder.join("Fertig"), &game).unwrap();
        fs::create_dir(setup.folder.join("Fertig")).unwrap();
        fs::write(setup.folder.join("Fertig/mein.txt"), "meins").unwrap();
        setup.install(ID, "Fertig").await;
        setup.assert_ready(ID);
        assert_eq!(setup.read("Fertig (2)/a.txt"), "eins");
        assert_eq!(setup.read("Fertig/mein.txt"), "meins");
    }

    #[test]
    fn invalid_entries_are_not_loaded() {
        let root =
            std::env::temp_dir().join(format!("archieve-games-{}-invalid", std::process::id()));
        fs::create_dir_all(&root).unwrap();
        let wanted = |id: &str, folder: &Path| serde_json::json!({ "id": id, "title": "x", "version": null, "folder": folder });
        let installed = |id: &str, folder: &Path| serde_json::json!({ "id": id, "title": "x", "folder": folder });
        let saved = serde_json::json!({
            "folder": root,
            "games": [installed("..", &root), installed("b2", Path::new("x")), installed("c3", &root)],
            "pending": [wanted("..", &root), wanted("d4", Path::new("x")), wanted("e5", &root)],
        });
        fs::write(root.join("games.json"), saved.to_string()).unwrap();
        let games = Games::load(&root, || {});
        let mut ids: Vec<_> = games.overview().games.into_iter().map(|g| g.id).collect();
        ids.sort();
        assert_eq!(ids, ["c3", "e5"]);
    }

    #[test]
    fn names_that_differ_only_in_case_clash() {
        let paths = |names: &[&str]| names.iter().map(PathBuf::from).collect::<Vec<_>>();
        assert!(clash(&paths(&["a/B.txt", "A/b.TXT"])));
        assert!(clash(&paths(&["Ä", "ä"])));
        assert!(!clash(&paths(&["a/b", "a/c", "b"])));
    }

    #[test]
    fn saying_no_to_windows_is_explained() {
        let error = start_failed(&io::Error::from_raw_os_error(1223));
        assert!(error.starts_with("Ohne deine Erlaubnis"), "{error}");
    }

    #[tokio::test]
    async fn folders_with_other_games_and_foreign_leftovers_stay() {
        let setup = Setup::new().await;
        setup.package("v1", false, &[("a.txt", b"eins")]);
        setup.install(ID, "Echt").await;
        let folder = setup.folder.join("Echt");
        let inner = folder.join("inner");
        fs::create_dir(&inner).unwrap();
        let refused = async || {
            let error = setup.games.uninstall(ID).await.unwrap_err();
            assert!(error.contains("nichts gelöscht"), "{error}");
            assert_eq!(setup.read("Echt/a.txt"), "eins");
        };

        // Another game was installed in a folder inside of it.
        let other = Installed {
            id: "b2".into(),
            title: "Innen".into(),
            version: None,
            folder: inner.join("Innen"),
            program: None,
        };
        fs::create_dir(&other.folder).unwrap();
        setup.games.change(|saved| saved.games.push(other)).unwrap();
        refused().await;
        setup
            .games
            .change(|saved| {
                saved.games.retain(|g| g.id == ID);
                // And a download is on its way there.
                saved.pending.push(Wanted {
                    id: "c3".into(),
                    title: "Unterwegs".into(),
                    version: None,
                    folder: inner.clone(),
                });
            })
            .unwrap();
        refused().await;
        setup.games.change(|saved| saved.pending.clear()).unwrap();

        // What lies where the leftovers go belongs to something else.
        let removed = setup.folder.join(WORKSHOP).join("a1-removed");
        fs::create_dir_all(&removed).unwrap();
        fs::write(removed.join(MARKER), r#"{"id":"b2"}"#).unwrap();
        refused().await;
        fs::rename(&folder, setup.root.join("moved")).unwrap();
        setup.games.uninstall(ID).await.unwrap();
        assert!(removed.join(MARKER).exists());
    }

    #[tokio::test]
    async fn no_folder_is_ever_taken_over() {
        let setup = Setup::new().await;
        setup.package("v1", false, &[("a.txt", b"eins")]);
        fs::create_dir_all(setup.folder.join("Doppelt")).unwrap();
        fs::write(setup.folder.join("Doppelt/mein.txt"), "meins").unwrap();
        setup.install(ID, "Doppelt").await;
        setup.install("b2", "Doppelt").await;
        setup.assert_ready(ID);
        setup.assert_ready("b2");
        assert_eq!(setup.read("Doppelt/mein.txt"), "meins");
        assert!(!setup.folder.join("Doppelt/a.txt").exists());
        assert_eq!(setup.read("Doppelt (2)/a.txt"), "eins");
        assert_eq!(setup.read("Doppelt (3)/a.txt"), "eins");

        setup.games.uninstall(ID).await.unwrap();
        assert!(setup.shown(ID).is_none());
        assert!(!setup.folder.join("Doppelt (2)").exists());
        assert!(!setup.folder.join(WORKSHOP).join("a1-removed").exists());
        assert_eq!(setup.read("Doppelt/mein.txt"), "meins");
        assert_eq!(setup.read("Doppelt (3)/a.txt"), "eins");
    }

    #[tokio::test]
    async fn only_the_folder_of_the_game_is_deleted() {
        let setup = Setup::new().await;
        setup.package("v1", false, &[("a.txt", b"eins")]);
        setup.install(ID, "Echt").await;
        let folder = setup.folder.join("Echt");
        let refused = async || {
            let error = setup.games.uninstall(ID).await.unwrap_err();
            assert!(error.contains("nichts gelöscht"), "{error}");
            assert_eq!(setup.read("Echt/a.txt"), "eins");
            assert!(setup.shown(ID).is_some());
        };

        let marker = fs::read(folder.join(MARKER)).unwrap();
        fs::remove_file(folder.join(MARKER)).unwrap();
        refused().await;
        fs::write(folder.join(MARKER), r#"{"id":"b2"}"#).unwrap();
        refused().await;
        fs::write(folder.join(MARKER), marker).unwrap();

        // The games folder lies in it.
        setup.games.set_folder(folder.join("games")).unwrap();
        refused().await;
        setup.games.set_folder(setup.folder.clone()).unwrap();

        #[cfg(unix)]
        {
            let moved = setup.root.join("moved");
            fs::rename(&folder, &moved).unwrap();
            std::os::unix::fs::symlink(&moved, &folder).unwrap();
            refused().await;
            fs::remove_file(&folder).unwrap();
            fs::rename(&moved, &folder).unwrap();
        }

        // An earlier attempt could not finish.
        let removed = setup.folder.join(WORKSHOP).join("a1-removed");
        fs::rename(&folder, &removed).unwrap();
        setup.games.uninstall(ID).await.unwrap();
        assert!(!removed.exists());
        assert!(setup.shown(ID).is_none());
    }

    #[test]
    fn the_games_folder_has_to_be_absolute() {
        let games = Games::load(Path::new("nowhere"), || {});
        assert!(games.set_folder("games".into()).is_err());
        assert_eq!(games.folder(), None);
    }

    #[cfg(unix)]
    #[tokio::test]
    async fn the_start_file_of_the_server_is_used_if_it_can_be() {
        for (named, expected) in [
            (Some("Bin\\game"), Some("Bin/game")),
            (Some("./tool.sh"), Some("tool.sh")),
            (None, Some("Start.sh")),
            (Some("fehlt.sh"), Some("Start.sh")),
            (Some("../outside.sh"), Some("Start.sh")),
            (Some("/bin/sh"), Some("Start.sh")),
        ] {
            let setup = Setup::new().await;
            fs::create_dir_all(&setup.folder).unwrap();
            fs::write(setup.folder.join("outside.sh"), "").unwrap();
            setup.package(
                "v1",
                false,
                &[("Start.sh", b""), ("tool.sh", b""), ("Bin/game", b"")],
            );
            setup.remote.lock().unwrap().start_file = named.map(Into::into);
            setup.install(ID, "Start").await;
            setup.assert_ready(ID);
            let program = setup.shown(ID).unwrap().program;
            assert_eq!(program.as_deref(), expected, "{named:?}");
            let listed = setup.games.programs(ID).unwrap();
            assert!(listed.contains(&program.unwrap()));
        }
    }

    #[cfg(unix)]
    #[tokio::test]
    async fn a_started_game_is_running_until_it_ends() {
        let setup = Setup::new().await;
        let script = b"#!/bin/sh\nwhile [ ! -e stop ]; do sleep 0.05; done\n";
        setup.package("v1", false, &[("run.sh", script)]);
        setup.install(ID, "Lauf").await;
        setup.games.start(ID).unwrap();
        assert_eq!(setup.shown(ID).unwrap().status, Status::Running);
        assert!(setup.games.start(ID).is_err());
        assert!(setup.games.uninstall(ID).await.is_err());
        fs::write(setup.folder.join("Lauf/stop"), "").unwrap();
        for _ in 0..500 {
            if setup.shown(ID).unwrap().status == Status::Ready {
                break;
            }
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
        setup.assert_ready(ID);

        // A link must not lead out of the game's folder.
        let program = setup.folder.join("Lauf/run.sh");
        fs::remove_file(&program).unwrap();
        std::os::unix::fs::symlink("/bin/true", &program).unwrap();
        assert!(setup.games.start(ID).is_err());
    }
}
