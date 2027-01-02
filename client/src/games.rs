//! The games on this computer: downloading, unpacking, starting and removing them.

use std::{
    collections::{HashMap, HashSet},
    convert::Infallible,
    fs, io,
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering},
    },
    time::{Duration, SystemTime, UNIX_EPOCH},
};

use serde::{Deserialize, Serialize};
use tokio::sync::watch;

use crate::{
    awake::Awake,
    connection::{Connection, NOT_SAVED, file_name, write_json},
    downloads::Downloads,
    drives::{self, Drive, DriveSpace},
    programs,
    shortcuts::{Places, Shortcuts},
    unpack::{STOPPED, inside},
};

#[path = "load.rs"]
mod load;
#[path = "moving.rs"]
mod moving;
#[path = "update.rs"]
mod update;

/// Where downloads wait inside the games folder until a game is complete.
const WORKSHOP: &str = ".archieve";
/// In a game's folder, says which game Archieve put there.
const MARKER: &str = ".archieve.json";
/// In the workshop, says that everything is unpacked and only has to move to its place.
const READY: &str = "ready";
const INTERRUPTED: &str = "Die Installation wurde unterbrochen.";
const UPDATE_INTERRUPTED: &str = "Das Update wurde unterbrochen.";
const NOT_LISTED: &str = "Diesen Ordner gibt es in deinen Einstellungen nicht mehr.";
pub(crate) const SYSTEM: &str = if cfg!(windows) {
    "windows"
} else if cfg!(target_os = "macos") {
    "mac"
} else {
    "linux"
};

/// One way to start a game, as the server names it.
#[derive(Clone, PartialEq, Debug, Serialize, Deserialize)]
struct StartEntry {
    name: Option<String>,
    /// Relative to the game's folder.
    path: String,
    arguments: Option<String>,
}

/// The entry the window wants to start. It only counts if it is one that was saved.
#[derive(Deserialize)]
pub struct Choice {
    path: String,
    arguments: Option<String>,
}

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
struct Saved {
    /// Where new games go, unless the user picks another one. An older client only knows this.
    folder: Option<PathBuf>,
    /// All games folders, the default among them. At most one per drive.
    folders: Vec<PathBuf>,
    games: Vec<Installed>,
    /// Not finished yet. They can go on after a restart.
    pending: Vec<Wanted>,
    /// Games being moved within a drive.
    renaming: Vec<moving::Renaming>,
    /// What moves left behind and is still to be removed.
    leftovers: Vec<moving::Leftover>,
}

#[derive(Clone, Serialize, Deserialize)]
struct Installed {
    id: String,
    title: String,
    version: Option<String>,
    folder: PathBuf,
    /// What starts the game, relative to its folder. None if the user has to choose.
    program: Option<String>,
    /// The ways to start it that the server names and that are there, the default first.
    #[serde(default)]
    entries: Vec<StartEntry>,
    /// The user chose `program` on this computer.
    #[serde(default)]
    by_hand: bool,
    /// An update is exchanging files of the game, so it cannot be started.
    #[serde(default)]
    unfinished: bool,
    /// Where the last update put files of the user aside.
    #[serde(default)]
    aside: Option<String>,
    /// When it last started or ended, in milliseconds since 1970.
    #[serde(default)]
    last_played: Option<u64>,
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
    /// An update of an installed game.
    #[serde(default)]
    update: bool,
    /// To be created when the installation is done.
    #[serde(default)]
    shortcuts: Places,
}

impl Wanted {
    fn workshop(&self) -> PathBuf {
        let workshop = self.folder.join(WORKSHOP);
        match self.update {
            true => workshop.join(format!("{}-update", self.id)),
            false => workshop.join(&self.id),
        }
    }
}

#[derive(Serialize, Deserialize)]
struct Ready {
    wanted: Option<String>,
    version: Option<String>,
    /// None if the server did not tell.
    #[serde(default)]
    entries: Option<Vec<StartEntry>>,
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
    Applying,
    Failed,
}

struct Job {
    status: Status,
    error: Option<String>,
    done: Arc<AtomicU64>,
    total: u64,
    stop: watch::Sender<bool>,
}

/// How an installation or update is doing.
pub struct Progress {
    pub status: Status,
    pub done: u64,
    pub total: u64,
    pub error: Option<String>,
    /// Downloads wait, as a game runs.
    pub paused: bool,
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
    entries: Vec<StartEntry>,
    /// Changes with the picture. None if there is none.
    picture: Option<u64>,
    update: Option<Updating>,
    aside: Option<String>,
    /// The games folder it lies in.
    folder: PathBuf,
    last_played: Option<u64>,
    moving: Option<moving::Moving>,
}

/// An update on its way.
#[derive(Serialize)]
pub struct Updating {
    version: Option<String>,
    status: Status,
    done: u64,
    total: u64,
    error: Option<String>,
    /// Files of the game are half exchanged.
    begun: bool,
}

/// What must not happen at the same time.
#[derive(Default)]
struct Busy {
    running: Vec<String>,
    /// Games whose files are being changed or removed.
    changing: HashSet<String>,
}

#[derive(Serialize)]
pub struct Overview {
    /// The default one.
    folder: Option<PathBuf>,
    folders: Vec<GamesFolder>,
    games: Vec<Shown>,
    /// Downloads wait, as a game runs.
    paused: bool,
}

#[derive(Serialize)]
pub struct GamesFolder {
    path: PathBuf,
    /// Installed there, or on their way.
    games: usize,
}

#[cfg(test)]
type Meanwhile = Box<dyn Fn(&Games, &Path) + Send + Sync>;

pub struct Games {
    file: PathBuf,
    pictures: PathBuf,
    saved: Mutex<Saved>,
    jobs: Mutex<HashMap<String, Job>>,
    busy: Mutex<Busy>,
    downloads: Arc<Downloads>,
    shortcuts: Option<Arc<Shortcuts>>,
    /// Games are installed one after the other.
    turn: tokio::sync::Mutex<()>,
    /// Held while a games folder is chosen, so that no two get onto one drive.
    choosing: Mutex<()>,
    /// Moves that wait, run or failed, in the order they were asked for.
    moves: Mutex<Vec<moving::Move>>,
    /// Games are moved one after the other.
    move_turn: Mutex<()>,
    /// Held while leftovers of moves are removed.
    tidying: Mutex<()>,
    /// Moves the folder of a game within a drive.
    rename_folder: fn(&Path, &Path) -> io::Result<()>,
    /// Tells the window to look again.
    changed: Box<dyn Fn() + Send + Sync>,
    /// How much is free on the drive of a folder.
    free_space: fn(&Path) -> io::Result<u64>,
    /// Whether two folders are on the same drive.
    same_drive: fn(&Path, &Path) -> bool,
    /// The drives of this computer.
    drives: fn() -> Vec<Drive>,
    /// The first wait before loading a file is tried again, halved.
    pause: Duration,
    /// Applying an update stops after so many steps, as if the client had died.
    #[cfg(test)]
    crash_after: Option<usize>,
    /// Called after each file or folder a move has copied.
    #[cfg(test)]
    meanwhile: Option<Meanwhile>,
}

impl Games {
    pub fn load(
        folder: &Path,
        downloads: Arc<Downloads>,
        changed: impl Fn() + Send + Sync + 'static,
    ) -> Self {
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
        saved.tidy_folders();
        // The ids and folders end up in paths that are written to and deleted.
        saved
            .games
            .retain(|game| valid_id(&game.id) && game.folder.is_absolute());
        saved
            .pending
            .retain(|wanted| valid_id(&wanted.id) && wanted.folder.is_absolute());
        saved
            .renaming
            .retain(|r| valid_id(&r.id) && r.from.is_absolute() && r.to.is_absolute());
        saved
            .leftovers
            .retain(|l| valid_id(&l.id) && l.path.is_absolute());
        moving::settle(&mut saved, &[]);
        update::restore(&mut saved);
        let jobs = saved.pending.iter().map(|wanted| {
            let mut job = Job::new();
            job.status = Status::Failed;
            job.error = Some(match wanted.update {
                true => UPDATE_INTERRUPTED.into(),
                false => INTERRUPTED.into(),
            });
            (wanted.id.clone(), job)
        });
        Self {
            jobs: Mutex::new(jobs.collect()),
            file,
            pictures: folder.join("pictures"),
            saved: Mutex::new(saved),
            busy: Mutex::default(),
            downloads,
            shortcuts: None,
            turn: tokio::sync::Mutex::default(),
            choosing: Mutex::default(),
            moves: Mutex::default(),
            move_turn: Mutex::default(),
            tidying: Mutex::default(),
            rename_folder: |from, to| update::rename(from, to, &mut 10),
            changed: Box::new(changed),
            free_space: |folder| fs4::available_space(folder),
            same_drive: drives::same,
            drives: drives::list,
            pause: Duration::from_secs(1),
            #[cfg(test)]
            crash_after: None,
            #[cfg(test)]
            meanwhile: None,
        }
    }

    pub fn with_shortcuts(mut self, shortcuts: Shortcuts) -> Self {
        self.shortcuts = Some(Arc::new(shortcuts));
        self
    }

    pub fn overview(&self) -> Overview {
        let saved = self.current();
        let jobs = self.jobs.lock().unwrap();
        let moves = self.moves.lock().unwrap();
        let busy = self.busy.lock().unwrap();
        let installed = saved.games.iter().map(|game| Shown {
            id: game.id.clone(),
            title: game.title.clone(),
            version: game.version.clone(),
            status: if busy.running.contains(&game.id) {
                Status::Running
            } else {
                Status::Ready
            },
            done: 0,
            total: 0,
            error: None,
            program: game.program.clone(),
            entries: game.entries.clone(),
            picture: self.picture_version(&game.id),
            update: (saved.pending.iter())
                .find(|w| w.update && w.id == game.id)
                .and_then(|wanted| {
                    let job = jobs.get(&wanted.id)?;
                    Some(Updating {
                        version: wanted.version.clone(),
                        status: job.status,
                        done: job.done.load(Ordering::Relaxed),
                        total: job.total,
                        error: job.error.clone(),
                        begun: game.unfinished,
                    })
                }),
            aside: game.aside.clone().filter(|a| Path::new(a).is_dir()),
            folder: game.folder.parent().map(PathBuf::from).unwrap_or_default(),
            last_played: game.last_played,
            moving: moves.iter().find(|m| m.id == game.id).map(|m| m.shown()),
        });
        let installing = saved.pending.iter().filter(|w| !w.update);
        let pending = installing.filter_map(|wanted| {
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
                entries: Vec::new(),
                picture: self.picture_version(&wanted.id),
                update: None,
                aside: None,
                folder: wanted.folder.clone(),
                last_played: None,
                moving: None,
            })
        });
        let mut games: Vec<Shown> = installed.chain(pending).collect();
        games.sort_by_cached_key(|g| g.title.to_lowercase());
        let folders = (saved.folders.iter())
            .map(|path| {
                let installed = saved.games.iter();
                let installed = installed.filter(|g| g.folder.parent() == Some(path));
                let coming = saved.pending.iter();
                let coming = coming.filter(|w| !w.update && w.folder == *path);
                GamesFolder {
                    path: path.clone(),
                    games: installed.count() + coming.count(),
                }
            })
            .collect();
        Overview {
            folder: saved.folder,
            folders,
            games,
            paused: self.downloads.paused(),
        }
    }

    /// What a restart of the client would cut off, in words for the user. None if no game is
    /// installing, updating, moving, being removed or running.
    pub fn occupied(&self) -> Option<&'static str> {
        let jobs = self.jobs.lock().unwrap();
        let moves = self.moves.lock().unwrap();
        let busy = self.busy.lock().unwrap();
        if !busy.running.is_empty() {
            Some("Es läuft noch ein Spiel. Beende es und versuche es dann noch einmal.")
        } else if jobs.values().any(|j| j.status != Status::Failed) {
            Some(
                "Es wird noch ein Spiel installiert oder aktualisiert. Warte, bis das fertig ist, und versuche es dann noch einmal.",
            )
        } else if moves.iter().any(|m| m.status != moving::MoveStatus::Failed) {
            Some(
                "Es wird noch ein Spiel verschoben. Warte, bis das fertig ist, und versuche es dann noch einmal.",
            )
        } else if !busy.changing.is_empty() {
            Some(
                "Es wird noch ein Spiel geändert oder gelöscht. Warte kurz und versuche es dann noch einmal.",
            )
        } else {
            None
        }
    }

    #[cfg(test)]
    pub fn folder(&self) -> Option<PathBuf> {
        self.current().folder
    }

    /// None if nothing is being installed or updated for the game.
    pub fn progress(&self, id: &str) -> Option<Progress> {
        let jobs = self.jobs.lock().unwrap();
        jobs.get(id).map(|job| Progress {
            status: job.status,
            done: job.done.load(Ordering::Relaxed),
            total: job.total,
            error: job.error.clone(),
            paused: self.downloads.paused(),
        })
    }

    pub fn installed(&self) -> Vec<String> {
        self.current().games.into_iter().map(|g| g.id).collect()
    }

    /// All games folders, and the default one.
    pub fn folders(&self) -> (Vec<PathBuf>, Option<PathBuf>) {
        let saved = self.current();
        (saved.folders, saved.folder)
    }

    /// The drives without a games folder. This can take a while.
    pub fn free_drives(&self) -> Vec<Drive> {
        let mut drives = (self.drives)();
        let (listed, _) = self.folders();
        drives
            .retain(|drive| !(listed.iter()).any(|folder| (self.same_drive)(&drive.root, folder)));
        drives
    }

    /// Adds a games folder, or puts it in the place of `replacing`. Games that are already
    /// installed stay where they are.
    pub fn choose_folder(&self, folder: PathBuf, replacing: Option<&Path>) -> Result<(), String> {
        if !folder.is_absolute() {
            return Err("Dieser Ordner lässt sich nicht verwenden.".into());
        }
        let _choosing = self.choosing.lock().unwrap();
        let listed = self.current().folders;
        if let Some(old) = replacing {
            if !listed.iter().any(|f| f == old) {
                return Err(NOT_LISTED.into());
            }
            if old == folder {
                return Ok(());
            }
        }
        if listed.contains(&folder) {
            return Err("Dieser Ordner ist schon eingetragen.".into());
        }
        let mut others = listed.iter().filter(|f| replacing != Some(f.as_path()));
        if let Some(other) = others.find(|other| (self.same_drive)(other, &folder)) {
            return Err(format!(
                "Auf diesem Laufwerk ist schon „{}“ eingetragen. Pro Laufwerk geht ein Ordner, du kannst ihn ändern.",
                other.display()
            ));
        }
        // A listed folder stands for its drive. If that cannot be told, it is refused too.
        if replacing.is_some_and(|old| !(self.same_drive)(old, &folder)) {
            return Err("Dieser Ordner liegt auf einem anderen Laufwerk. Füge es über „Laufwerk hinzufügen“ hinzu.".into());
        }
        fs::create_dir_all(folder.join(WORKSHOP)).map_err(|_| {
            "In diesen Ordner kann Archieve nicht schreiben. Wähle einen anderen.".to_string()
        })?;
        self.try_change(|saved| {
            match replacing {
                Some(old) => {
                    // It may have been removed in the meantime.
                    let place = saved.folders.iter_mut().find(|f| *f == old);
                    place.ok_or(NOT_LISTED)?.clone_from(&folder);
                    if saved.folder.as_deref() == Some(old) {
                        saved.folder = Some(folder);
                    }
                }
                None => {
                    saved.folders.push(folder.clone());
                    saved.folder.get_or_insert(folder);
                }
            }
            Ok(())
        })
    }

    /// Where new games go from now on.
    pub fn set_default_folder(&self, folder: &Path) -> Result<(), String> {
        self.try_change(|saved| {
            if !saved.folders.iter().any(|f| f == folder) {
                return Err(NOT_LISTED.into());
            }
            saved.folder = Some(folder.into());
            Ok(())
        })
    }

    /// Only forgets the folder. Nothing on the drive is touched, and its games stay.
    pub fn remove_folder(&self, folder: &Path) -> Result<(), String> {
        self.try_change(|saved| {
            if !saved.folders.iter().any(|f| f == folder) {
                return Err(NOT_LISTED.into());
            }
            if saved.folders.len() == 1 {
                return Err("Einen Ordner brauchst du mindestens. Du kannst ihn ändern.".into());
            }
            saved.folders.retain(|f| f != folder);
            if saved.folder.as_deref() == Some(folder) {
                saved.folder = saved.folders.first().cloned();
            }
            Ok(())
        })
    }

    /// Free bytes on the drive of a games folder. None if it cannot be read.
    pub fn space_of(&self, folder: &Path) -> Option<u64> {
        if !self.current().folders.iter().any(|f| f == folder) {
            return None;
        }
        (self.free_space)(folder).ok()
    }

    /// The drive of a games folder, or of a folder that still holds games. None for other
    /// folders, and if it cannot be reached. This can take a while.
    pub fn drive_of(&self, folder: &Path) -> Option<DriveSpace> {
        let saved = self.current();
        let known = saved.folders.iter().any(|f| f == folder)
            || saved
                .games
                .iter()
                .any(|g| g.folder.parent() == Some(folder))
            || saved.pending.iter().any(|w| w.folder == folder);
        known.then(|| drives::of(folder))?
    }

    /// Bytes that a game takes on its drive, with what waits in the workshop. None if the
    /// folder is not there. This can take a while.
    pub fn size_of(&self, id: &str) -> Option<u64> {
        let saved = self.current();
        let (folder, workshop) = match saved.games.into_iter().find(|g| g.id == id) {
            Some(game) => {
                let workshop = update::workshop_of(&game.folder, id);
                (game.folder, workshop)
            }
            None => {
                let wanted = saved.pending.into_iter().find(|w| w.id == id)?;
                (wanted.workshop(), None)
            }
        };
        // A link in its place would lead elsewhere.
        let there = fs::symlink_metadata(&folder).is_ok_and(|found| found.is_dir());
        there.then(|| load::usage(&folder) + workshop.map_or(0, |w| load::usage(&w)))
    }

    /// Notes that the game is wanted. `install` then does the work.
    /// Without a folder, it goes into the default one.
    pub fn prepare(
        &self,
        id: &str,
        title: &str,
        version: Option<String>,
        folder: Option<PathBuf>,
    ) -> Result<(), String> {
        self.prepare_with(id, title, version, folder, None)
    }

    /// Like `prepare`. Without a word about shortcuts, an earlier attempt's wish still counts.
    pub fn prepare_with(
        &self,
        id: &str,
        title: &str,
        version: Option<String>,
        folder: Option<PathBuf>,
        shortcuts: Option<Places>,
    ) -> Result<(), String> {
        if !valid_id(id) {
            return Err("Dieses Spiel gibt es nicht.".into());
        }
        let saved = self.current();
        // A retry goes on where the download already is, even if that folder is not listed anymore.
        let earlier = saved.pending.iter().find(|w| w.id == id);
        let shortcuts = shortcuts
            .or(earlier.map(|w| w.shortcuts))
            .unwrap_or_default();
        let target = match (earlier, folder) {
            (Some(earlier), _) => earlier.folder.clone(),
            (None, Some(folder)) if saved.folders.contains(&folder) => folder,
            (None, Some(_)) => return Err(NOT_LISTED.into()),
            (None, None) => saved
                .folder
                .ok_or("Wähle zuerst einen Ordner für deine Spiele.")?,
        };
        if saved.games.iter().any(|g| g.id == id) {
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
            saved.pending.retain(|w| w.id != id);
            saved.pending.push(Wanted {
                id: id.into(),
                title: title.into(),
                version,
                folder: target,
                update: false,
                shortcuts,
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
                Some(_turn) => tokio::select! {
                    result = self.work(connection, id, &mut stop) => result,
                    never = self.keep_awake() => match never {},
                },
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

    /// Keeps the computer awake, but not while downloads wait for a game: one that is left open
    /// must not keep it up all night.
    async fn keep_awake(&self) -> Infallible {
        loop {
            {
                let _awake = Awake::new();
                self.downloads.until_paused().await;
            }
            self.downloads.resumed().await;
        }
    }

    /// Stops an installation, or gives up one that failed. What was loaded so far is removed.
    pub fn cancel(&self, id: &str) {
        let failed = {
            let mut jobs = self.jobs.lock().unwrap();
            let Some(job) = jobs.get_mut(id) else { return };
            // Files that are half exchanged can only be finished.
            if job.status == Status::Applying || self.is_unfinished(id) {
                return;
            }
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
        let update = self
            .current()
            .pending
            .iter()
            .any(|w| w.id == id && w.update);
        let _ = self.change(|saved| saved.pending.retain(|w| w.id != id));
        // The game that was to be updated keeps its picture.
        if !update {
            let _ = fs::remove_file(self.pictures.join(id));
        }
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
            if !wanted.update {
                delete_settled(&wanted.folder, &protected, &id)?;
            }
            // If the drive is gone, there is nothing that could be done.
            let _ = remove(&wanted.workshop());
            Ok(())
        }
    }

    /// Folders that must survive when the game is deleted.
    fn protected(&self, id: &str) -> Vec<PathBuf> {
        let saved = self.current();
        let games = saved.games.into_iter().filter(|g| g.id != id);
        (saved.folders.into_iter())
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
        if wanted.update {
            return self.update_game(connection, &wanted, stop).await;
        }
        let games = wanted.folder.clone();
        let workshop = wanted.workshop();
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
                // Otherwise half a game would count as complete after the next break.
                match fs::remove_file(workshop.join(READY)) {
                    Err(e) if e.kind() != io::ErrorKind::NotFound => return Err(not_written(&e)),
                    _ => {}
                }
                let loaded = self
                    .load_game(connection, &wanted, &workshop, &game, stop.clone(), None)
                    .await?
                    .ok_or(INTERRUPTED)?;
                let (version, entries) = (loaded.version, loaded.entries);
                let (folder, files) = (game.clone(), loaded.files);
                blocking(move || update::note_installed(&folder, &files))
                    .await
                    .map_err(|e| not_written(&e))?;
                let ready = Ready {
                    wanted: wanted.version.clone(),
                    version,
                    entries,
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
        let (folder, entries, program) = blocking(move || {
            let mut ready = ready;
            let folder = match settled {
                Some(folder) => folder,
                None => settle(&games, &title, &game_id, &mut ready)?,
            };
            let entries = usable(&folder, ready.entries.unwrap_or_default());
            let (program, _) = default_program(&folder, &title, None, false, &entries);
            Ok((folder, entries, program))
        })
        .await
        .map_err(|e| not_written(&e))?;
        let (title, shortcuts) = (wanted.title.clone(), wanted.shortcuts);
        self.change(|saved| {
            saved.pending.retain(|w| w.id != id);
            saved.games.retain(|g| g.id != id);
            saved.games.push(Installed {
                id: id.into(),
                title: wanted.title,
                version,
                folder: folder.clone(),
                program: program.clone(),
                entries,
                by_hand: false,
                unfinished: false,
                aside: None,
                last_played: None,
            });
        })?;
        // Only now, so that nothing is loaded again if saving failed.
        let _ = blocking(move || remove(&workshop)).await;
        self.take_icon(id, &folder, program.as_deref());
        self.create_shortcuts(id, title, shortcuts).await;
        Ok(())
    }

    /// A failure does not make the installation fail.
    async fn create_shortcuts(&self, id: &str, title: String, wanted: Places) {
        let Some(shortcuts) = self.shortcuts.clone() else {
            return;
        };
        if wanted == Places::default() {
            return;
        }
        let picture = self.picture(id).map(|(_, bytes)| bytes);
        let id = id.to_owned();
        let _ = tokio::task::spawn_blocking(move || {
            let _alone = shortcuts.alone();
            let there = shortcuts.places(&id);
            let places = Places {
                desktop: there.desktop || wanted.desktop,
                menu: there.menu || wanted.menu,
            };
            let _ = shortcuts.set(&id, &title, places, picture.as_deref());
        })
        .await;
    }

    /// Where an installed game has shortcuts.
    pub fn shortcuts_of(&self, id: &str) -> Result<Places, String> {
        self.game(id)?;
        let shortcuts = self.shortcuts.as_ref();
        Ok(shortcuts.map(|s| s.places(id)).unwrap_or_default())
    }

    pub fn set_shortcuts(&self, id: &str, places: Places) -> Result<(), String> {
        let shortcuts = self
            .shortcuts
            .as_ref()
            .ok_or("Die Verknüpfung lässt sich nicht anlegen. Bitte versuche es noch einmal.")?;
        // Looked at under the lock, so that nothing is created for a game that is just removed.
        let _alone = shortcuts.alone();
        let game = self.game(id)?;
        let picture = self.picture(id).map(|(_, bytes)| bytes);
        shortcuts.set(id, &game.title, places, picture.as_deref())
    }

    /// None if the game is not installed.
    pub fn title_of(&self, id: &str) -> Option<String> {
        self.game(id).ok().map(|game| game.title)
    }

    pub async fn uninstall(self: &Arc<Self>, id: &str) -> Result<(), String> {
        self.game(id)?;
        let _changing = self.begin_removal(id)?;
        // An original that a move could not delete gets another try.
        let (games, moved) = (self.clone(), id.to_owned());
        let _ = tokio::task::spawn_blocking(move || games.clear_leftovers(Some(&moved))).await;
        // Read only now, as a move may just have changed its folder.
        let game = self.game(id)?;
        let leftover = update::workshop_of(&game.folder, id);
        let (folder, protected, owner) = (game.folder, self.protected(id), id.to_owned());
        tokio::task::spawn_blocking(move || delete(&folder, &protected, &owner))
            .await
            .map_err(|e| format!("Das Spiel lässt sich nicht löschen: {e}"))??;
        self.change(|saved| {
            saved.games.retain(|g| g.id != id);
            saved.pending.retain(|w| w.id != id);
        })?;
        // A failed update goes with the game.
        self.jobs.lock().unwrap().remove(id);
        if let Some(shortcuts) = self.shortcuts.clone() {
            let id = id.to_owned();
            let _ = tokio::task::spawn_blocking(move || {
                let _alone = shortcuts.alone();
                shortcuts.remove(&id);
            })
            .await;
        }
        if let Some(workshop) = leftover {
            let _ = tokio::task::spawn_blocking(move || remove(&workshop)).await;
        }
        let _ = fs::remove_file(self.pictures.join(id));
        (self.changed)();
        Ok(())
    }

    /// Everything in the game's folder that could start it, best guess first.
    pub fn programs(&self, id: &str) -> Result<Vec<String>, String> {
        let game = self.game(id)?;
        let mut found = programs::candidates(&game.folder, &game.title);
        // The server may have named files that would not be found here.
        let mut named = Vec::new();
        for path in game.entries.into_iter().map(|e| e.path).chain(game.program) {
            if !found.contains(&path)
                && !named.contains(&path)
                && startable(&game.folder, &path).is_some()
            {
                named.push(path);
            }
        }
        found.splice(0..0, named);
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
                // Choosing the default of the server means following it again.
                game.by_hand = game.entries.first().is_none_or(|e| e.path != program);
            }
        })?;
        self.take_icon(id, &game.folder, Some(program));
        (self.changed)();
        Ok(())
    }

    /// Asks the server again what starts the game. Without an answer, nothing changes.
    pub async fn refresh_starts(&self, connection: &Connection, id: &str) -> Result<(), String> {
        // Taken before asking, so that nothing is overwritten that changes meanwhile.
        let old = self.game(id)?;
        let address = format!("/api/games/{id}");
        let Some(named) = self.load_page(connection, id, &address, false).await else {
            return Ok(());
        };
        let mut new = old.clone();
        let new = blocking(move || {
            // Without the folder, nothing could be told about its files.
            if !new.folder.is_dir() {
                return Ok(None);
            }
            new.entries = usable(&new.folder, named);
            (new.program, new.by_hand) = default_program(
                &new.folder,
                &new.title,
                new.program.take(),
                new.by_hand,
                &new.entries,
            );
            Ok(Some(new))
        })
        .await
        .map_err(|e| not_written(&e))?;
        let Some(new) = new.filter(|new| !new.starts_like(&old)) else {
            return Ok(());
        };
        if self.keep_starts(&old, &new)? {
            if new.program != old.program {
                self.take_icon(id, &new.folder, new.program.as_deref());
            }
            (self.changed)();
        }
        Ok(())
    }

    /// Saves how `new` starts, unless the game is no longer what `old` was.
    fn keep_starts(&self, old: &Installed, new: &Installed) -> Result<bool, String> {
        // Held while saving, so that no update begins in between.
        let busy = self.busy.lock().unwrap();
        if busy.changing.contains(&old.id) {
            return Ok(false);
        }
        let mut kept = false;
        self.change(|saved| {
            let same = saved.games.iter_mut().find(|g| {
                g.id == old.id
                    && !g.unfinished
                    && g.folder == old.folder
                    && g.version == old.version
                    && g.starts_like(old)
            });
            if let Some(game) = same {
                game.entries = new.entries.clone();
                game.program = new.program.clone();
                game.by_hand = new.by_hand;
                kept = true;
            }
        })?;
        Ok(kept)
    }

    /// Without an entry, the default program starts.
    pub fn start(self: &Arc<Self>, id: &str, entry: Option<Choice>) -> Result<(), String> {
        self.settle_renames();
        let game = self.game(id)?;
        if self.is_moving(id) {
            return Err("Das Spiel wird gerade verschoben.".into());
        }
        if game.unfinished {
            return Err("Das letzte Update ist noch nicht fertig. Setze es zuerst fort.".into());
        }
        // Arguments only ever come from what is saved, never from the window.
        let (chosen, arguments) = match entry {
            Some(wanted) => game
                .entries
                .into_iter()
                .find(|e| e.path == wanted.path && e.arguments == wanted.arguments)
                .map(|e| (e.path, e.arguments))
                .ok_or("Diesen Eintrag gibt es nicht mehr.")?,
            None => {
                let program = game
                    .program
                    .ok_or("Wähle zuerst, welche Datei das Spiel startet.")?;
                let entry = game.entries.into_iter().find(|e| e.path == program);
                (program, entry.and_then(|e| e.arguments))
            }
        };
        let program = startable(&game.folder, &chosen).ok_or_else(|| {
            let missing = game.folder.join(&chosen);
            format!(
                "„{}“ gibt es nicht mehr. Ist das Laufwerk verbunden?",
                missing.display()
            )
        })?;
        {
            let mut busy = self.busy.lock().unwrap();
            // Looked at under the lock, so that no update begins in between.
            if self.is_unfinished(id) {
                return Err(
                    "Das letzte Update ist noch nicht fertig. Setze es zuerst fort.".into(),
                );
            }
            if busy.changing.contains(id) {
                return Err("Das Spiel wird gerade aktualisiert, verschoben oder gelöscht.".into());
            }
            // A move may have ended since the file was looked up.
            if self.game(id)?.folder != game.folder {
                return Err("Das Spiel wurde gerade verschoben. Starte es noch einmal.".into());
            }
            if busy.running.iter().any(|r| r == id) {
                return Err("Das Spiel läuft schon.".into());
            }
            busy.running.push(id.into());
            self.downloads.set_running(true);
        }
        let started = programs::start(&program, arguments.as_deref());
        let (games, id) = (self.clone(), id.to_owned());
        let ended = move |played: bool| {
            if played {
                games.note_played(&id);
            }
            {
                let mut busy = games.busy.lock().unwrap();
                busy.running.retain(|r| *r != id);
                games.downloads.set_running(!busy.running.is_empty());
            }
            (games.changed)();
        };
        match started {
            Ok(wait) => {
                self.note_played(&game.id);
                (self.changed)();
                std::thread::spawn(move || {
                    wait();
                    ended(true);
                });
                Ok(())
            }
            Err(e) => {
                ended(false);
                Err(start_failed(&e))
            }
        }
    }

    /// Not being able to save this must not get in the way of playing.
    fn note_played(&self, id: &str) {
        let now = SystemTime::now().duration_since(UNIX_EPOCH).ok();
        let now = now.map(|now| now.as_millis() as u64);
        let _ = self.change(|saved| {
            for game in saved.games.iter_mut().filter(|g| g.id == id) {
                game.last_played = now;
            }
        });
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
        let age = changed.duration_since(UNIX_EPOCH).ok()?;
        Some(age.as_millis() as u64)
    }

    /// Keeps the cover if asked to, and returns how the server says the game starts on this
    /// system. None if the page could not be read.
    async fn load_page(
        &self,
        connection: &Connection,
        id: &str,
        address: &str,
        keep_cover: bool,
    ) -> Option<Vec<StartEntry>> {
        let page = connection.read::<serde_json::Value>(address).await.ok()?;
        if keep_cover
            && let Some(cover) = page["cover"].as_str()
            && let Some(media) = connection.media(cover, None).await
        {
            self.keep_picture(id, &media.bytes);
        }
        Some(match page["startEntries"].as_array() {
            Some(all) => (all.iter())
                .filter(|e| e["system"] == SYSTEM)
                .filter_map(|e| StartEntry::deserialize(e).ok())
                .collect(),
            // An older server only names one file.
            None => (page["startFiles"][SYSTEM].as_str())
                .map(|path| StartEntry {
                    name: None,
                    path: path.into(),
                    arguments: None,
                })
                .into_iter()
                .collect(),
        })
    }

    fn take_icon(&self, id: &str, folder: &Path, program: Option<&str>) {
        let program = program.and_then(|p| inside(folder, p));
        if let Some(icon) = program.and_then(|p| programs::icon(&p)) {
            self.keep_picture(id, &icon);
            if let Some(shortcuts) = &self.shortcuts {
                shortcuts.refresh_icon(id, Some(&icon));
            }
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
        self.try_change(|saved| {
            change(saved);
            Ok(())
        })
    }

    /// A change that fails has to leave everything as it was, and nothing is written.
    fn try_change(
        &self,
        change: impl FnOnce(&mut Saved) -> Result<(), String>,
    ) -> Result<(), String> {
        let mut saved = self.saved.lock().unwrap();
        change(&mut saved)?;
        write_json(&self.file, &*saved).map_err(|_| NOT_SAVED.into())
    }
}

impl Saved {
    /// An older client only wrote `folder`, and the file may have been edited by hand.
    fn tidy_folders(&mut self) {
        let mut seen = HashSet::new();
        self.folders
            .retain(|f| f.is_absolute() && seen.insert(f.clone()));
        match self.folder.clone().filter(|f| f.is_absolute()) {
            Some(default) if !self.folders.contains(&default) => self.folders.insert(0, default),
            Some(_) => {}
            None => self.folder = self.folders.first().cloned(),
        }
    }
}

impl Installed {
    fn starts_like(&self, other: &Self) -> bool {
        self.program == other.program
            && self.by_hand == other.by_hand
            && self.entries == other.entries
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
pub(crate) fn valid_id(id: &str) -> bool {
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

/// The entries that can be used, with their paths in the same form as the ones found here.
fn usable(folder: &Path, entries: Vec<StartEntry>) -> Vec<StartEntry> {
    (entries.into_iter())
        .filter_map(|mut entry| {
            entry.path = relative(folder, &entry.path)?;
            Some(entry)
        })
        .collect()
}

/// What starts by default, and whether that is still the user's choice. `known` is what
/// started the game before.
fn default_program(
    folder: &Path,
    title: &str,
    known: Option<String>,
    by_hand: bool,
    entries: &[StartEntry],
) -> (Option<String>, bool) {
    let there = |path: &str| startable(folder, path).is_some();
    let known = known.filter(|path| there(path));
    if by_hand && known.is_some() {
        return (known, true);
    }
    let first = entries.iter().find(|e| there(&e.path));
    let program = first.map(|e| e.path.clone()).or(known).or_else(|| {
        let mut found = programs::candidates(folder, title);
        // Old programs of the user are not the game.
        found.retain(|p| !p.starts_with(update::ASIDE));
        programs::obvious(&found, title)
    });
    (program, false)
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

fn not_written(error: &io::Error) -> String {
    match error.kind() {
        io::ErrorKind::StorageFull => "Auf dem Laufwerk ist kein Platz mehr.".into(),
        _ => format!("Archieve kann nicht in deinen Spieleordner schreiben: {error}"),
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
pub(crate) mod tests {
    use super::*;
    use crate::{connection::tests::serve, remote::CHANGED, unpack::tests::zip};
    use std::sync::atomic::AtomicU32;
    use url::form_urlencoded;

    pub(crate) const ID: &str = "a1";
    const SEVEN_ZIP: &[u8] = include_bytes!("../tests/two-files.7z");

    /// Name, whether it is an archive, and its files.
    type Served = (String, bool, Vec<(String, Vec<u8>)>);

    /// What the server has, and what was asked of it.
    #[derive(Default)]
    pub(crate) struct Remote {
        pub(super) packages: Vec<Served>,
        start_file: Option<String>,
        /// The "startEntries" of the game's page. Without, it is an older server.
        pub(super) start_entries: Option<serde_json::Value>,
        /// The game's page cannot be read.
        pub(super) no_page: bool,
        /// The next file is only sent up to here, then the connection closes.
        pub(super) break_at: Option<usize>,
        /// The first answer that starts behind the beginning and reaches over this position
        /// of the file ends there, and the connection closes.
        pub(super) cut: Option<usize>,
        /// Ignores Range, like a server that cannot send parts of a file.
        pub(super) whole: bool,
        /// Replaces the first file when the connection breaks.
        pub(super) change_to: Option<Vec<u8>>,
        /// After a break, files are answered with this status.
        pub(super) then: Option<u16>,
        broken: bool,
        /// The path of each file that was asked for, and the Range.
        pub(super) asked: Vec<(String, Option<String>)>,
        /// Knows "compress" and "from". Otherwise it is an older server, which ignores them.
        pub(super) zstd: bool,
        /// Answers with something that is not the zstd it says it is.
        pub(super) garbage: bool,
        /// The path and "from" of each file that was asked for compressed.
        pub(super) compressed: Vec<(String, u64)>,
        /// How many bytes of files were sent.
        pub(super) sent: usize,
        /// The versions as the server lists them, with their packages and whether it is the
        /// newest. Without any, all packages make up version 1.0.
        pub(super) releases: Vec<(String, Vec<String>, bool)>,
        /// The "from" and "version" of the packages that are updates.
        pub(super) updates: HashMap<String, (String, String)>,
        /// What versions were called before they were renamed.
        pub(super) formerly: HashMap<String, Vec<String>>,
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

    pub(crate) fn respond(remote: &Mutex<Remote>, request: &str) -> Vec<u8> {
        // A cancelled client may close a connection without asking anything.
        let Some(address) = request.split(' ').nth(1) else {
            return Vec::new();
        };
        let mut remote = remote.lock().unwrap();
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
                .map(|p| {
                    let update = remote.updates.get(&p.0);
                    serde_json::json!({
                        "name": p.0,
                        "isArchive": p.1,
                        "system": SYSTEM,
                        "size": p.2.iter().map(|f| f.1.len()).sum::<usize>(),
                        "from": update.map(|u| &u.0),
                        "version": update.map(|u| &u.1),
                    })
                })
                .collect();
            let mut versions: Vec<_> = remote
                .releases
                .iter()
                .map(|(version, packages, newest)| serde_json::json!({ "version": version, "system": SYSTEM, "isNewest": newest, "packages": packages, "formerly": remote.formerly.get(version).map_or(&[][..], Vec::as_slice) }))
                .collect();
            if versions.is_empty() {
                versions.push(serde_json::json!({ "version": "1.0", "system": SYSTEM, "isNewest": true, "packages": names }));
            }
            return json(serde_json::json!({
                "versions": versions,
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
            if remote.no_page {
                return answer("500 Internal Server Error", "", b"", 0);
            }
            if let Some(entries) = &remote.start_entries {
                // The old field is still sent, and does not count then.
                return json(serde_json::json!({
                    "startFiles": { SYSTEM: "alt.sh" },
                    "startEntries": entries,
                }));
            }
            return match &remote.start_file {
                Some(file) => json(serde_json::json!({ "startFiles": { SYSTEM: file } })),
                // An older server.
                None => json(serde_json::json!({})),
            };
        }
        let range = header("range");
        remote.asked.push((query["path"].clone(), range.clone()));
        let from = query
            .get("from")
            .and_then(|from| from.parse::<usize>().ok());
        let compress = query.get("compress").is_some_and(|c| c == "zstd");
        if compress {
            let asked = (query["path"].clone(), from.unwrap_or(0) as u64);
            remote.compressed.push(asked);
        }
        let compress = compress && remote.zstd;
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
        let all = bytes.len();
        if compress && header("if-match").is_some_and(|wanted| wanted != tag) {
            return answer("412 Precondition Failed", "", b"", 0);
        }
        let part = range
            .as_ref()
            .filter(|_| !compress && !remote.whole && header("if-range").as_ref() == Some(&tag))
            .and_then(|r| {
                let (begin, last) = r.strip_prefix("bytes=")?.split_once('-')?;
                let end = last.parse().map_or(all, |last: usize| all.min(last + 1));
                Some((begin.parse::<usize>().ok()?, end))
            });
        let headers = format!("ETag: {tag}\r\n");
        // Without ranges, only loading the file itself breaks, not looking into it.
        let mut send = if remote.whole && range.is_some() {
            None
        } else {
            remote.break_at.take()
        };
        if let (Some(cut), Some((begin, end))) = (remote.cut, part)
            && (1..cut).contains(&begin)
            && cut < end
        {
            remote.cut = None;
            send = Some(cut - begin);
        }
        if send.is_some() {
            remote.broken = true;
            if let Some(next) = remote.change_to.take() {
                remote.packages[index].2[0].1 = next;
            }
        }
        let send = send.unwrap_or(usize::MAX);
        let (status, headers, body) = match part {
            Some((begin, end)) => {
                let range = format!("Content-Range: bytes {begin}-{}/{all}\r\n", end - 1);
                let body = bytes[begin..end].to_vec();
                ("206 Partial Content", headers + &range, body)
            }
            None if compress => {
                let rest = &bytes[from.unwrap_or(0)..];
                let packed = zstd::encode_all(rest, 1).unwrap();
                let encoded = headers.clone() + "Content-Encoding: zstd\r\n";
                if remote.garbage {
                    ("200 OK", encoded, b"no zstd at all".to_vec())
                } else if rest.len() >= 1024 && packed.len() * 100 <= rest.len() * 95 {
                    ("200 OK", encoded, packed)
                } else {
                    ("200 OK", headers, rest.to_vec())
                }
            }
            None => ("200 OK", headers, bytes),
        };
        remote.sent += send.min(body.len());
        answer(status, &headers, &body, send)
    }

    /// The temporary folder is one drive, so the tests say what counts as one.
    fn load(root: &Path) -> Arc<Games> {
        let data = root.join("data");
        let downloads = Arc::new(Downloads::load(&data));
        let mut games = Games::load(&data, downloads, || {});
        games.same_drive = |_, _| false;
        Arc::new(games)
    }

    pub(crate) struct Setup {
        pub(crate) root: PathBuf,
        pub(crate) folder: PathBuf,
        pub(crate) remote: Arc<Mutex<Remote>>,
        pub(crate) connection: Connection,
        pub(crate) games: Arc<Games>,
    }

    impl Setup {
        pub(crate) async fn new() -> Self {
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
            let games = load(&root);
            games.choose_folder(folder.clone(), None).unwrap();
            Self {
                root,
                folder,
                remote,
                connection,
                games,
            }
        }

        /// Puts `new` in the place of the only games folder, which for this counts as on the
        /// same drive.
        fn replace(&mut self, old: &Path, new: &Path) {
            assert_eq!(self.games.folders().0, [old]);
            let games = Arc::get_mut(&mut self.games).unwrap();
            games.same_drive = |_, _| true;
            games.choose_folder(new.into(), Some(old)).unwrap();
            games.same_drive = |_, _| false;
        }

        pub(crate) fn package(&self, name: &str, is_archive: bool, files: &[(&str, &[u8])]) {
            let files = files
                .iter()
                .map(|(path, bytes)| (path.to_string(), bytes.to_vec()))
                .collect();
            let mut remote = self.remote.lock().unwrap();
            remote.packages.push((name.into(), is_archive, files));
        }

        pub(super) async fn install(&self, id: &str, title: &str) {
            self.games.prepare(id, title, None, None).unwrap();
            self.games.install(&self.connection, id).await;
        }

        pub(crate) fn shown(&self, id: &str) -> Option<Shown> {
            self.games.overview().games.into_iter().find(|g| g.id == id)
        }

        pub(super) fn assert_ready(&self, id: &str) {
            let shown = self.shown(id).unwrap();
            assert_eq!(
                (shown.status, shown.error),
                (Status::Ready, None),
                "not installed"
            );
        }

        pub(super) fn error(&self) -> String {
            let shown = self.shown(ID).unwrap();
            assert_eq!(shown.status, Status::Failed);
            shown.error.unwrap()
        }

        pub(super) fn read(&self, path: &str) -> String {
            fs::read_to_string(self.folder.join(path)).unwrap()
        }

        pub(super) fn asked(&self) -> Vec<(String, Option<String>)> {
            std::mem::take(&mut self.remote.lock().unwrap().asked)
        }

        pub(crate) fn workshop(&self) -> PathBuf {
            self.folder.join(WORKSHOP).join(ID)
        }

        /// What the games allow downloads to do.
        pub(crate) fn downloads(&self) -> Arc<Downloads> {
            self.games.downloads.clone()
        }

        /// Gives up on a server that does not send files after milliseconds.
        pub(crate) fn hurry(&mut self) {
            let games = Arc::get_mut(&mut self.games).expect("not shared yet");
            games.pause = Duration::from_millis(1);
        }

        pub(crate) fn restart(&mut self) {
            self.games = load(&self.root);
        }
    }

    /// The "startEntries" of a page, with one for another system in front.
    pub(super) fn entries(list: &[(&str, Option<&str>)]) -> Option<serde_json::Value> {
        let other = serde_json::json!({ "system": "amiga", "name": null, "path": "Start.sh", "arguments": "-amiga" });
        let list = list.iter().map(|(path, arguments)| {
            serde_json::json!({ "system": SYSTEM, "name": null, "path": path, "arguments": arguments })
        });
        Some(std::iter::once(other).chain(list).collect())
    }

    pub(super) fn paths(shown: &Shown) -> Vec<&str> {
        shown.entries.iter().map(|e| e.path.as_str()).collect()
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
        let other = setup.root.join("other");
        setup.replace(&setup.folder.clone(), &other);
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
        let mut setup = Setup::new().await;
        setup.package("v1", false, &[("a.bin", &long())]);
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.break_at = Some(30_000);
            remote.then = Some(503);
        }
        // While it is loading.
        setup.games.prepare(ID, "Weg", None, None).unwrap();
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
        let other = setup.root.join("other");
        setup.replace(&setup.folder.clone(), &other);
        setup.games.cancel(ID);
        assert!(setup.shown(ID).is_none());
        assert!(!setup.workshop().exists());
    }

    #[tokio::test]
    async fn what_is_unpacked_is_not_loaded_again() {
        let mut setup = Setup::new().await;
        setup.package("v1", false, &[("a.txt", b"eins")]);
        setup.games.prepare(ID, "Fertig", None, None).unwrap();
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
            entries: None,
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
        setup.games.prepare(ID, "Fertig", None, None).unwrap();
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
        let games = Games::load(&root, Arc::new(Downloads::load(&root)), || {});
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
            entries: Vec::new(),
            by_hand: false,
            unfinished: false,
            aside: None,
            last_played: None,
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
                    update: false,
                    shortcuts: Default::default(),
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
        let mut setup = Setup::new().await;
        setup.package("v1", false, &[("a.txt", b"eins")]);
        setup.install(ID, "Echt").await;
        let folder = setup.folder.join("Echt");
        let refused = async |setup: &Setup| {
            let error = setup.games.uninstall(ID).await.unwrap_err();
            assert!(error.contains("nichts gelöscht"), "{error}");
            assert_eq!(setup.read("Echt/a.txt"), "eins");
            assert!(setup.shown(ID).is_some());
        };

        let marker = fs::read(folder.join(MARKER)).unwrap();
        fs::remove_file(folder.join(MARKER)).unwrap();
        refused(&setup).await;
        fs::write(folder.join(MARKER), r#"{"id":"b2"}"#).unwrap();
        refused(&setup).await;
        fs::write(folder.join(MARKER), marker).unwrap();

        // The games folder lies in it.
        let games_folder = setup.folder.clone();
        let inside = folder.join("games");
        setup.replace(&games_folder, &inside);
        refused(&setup).await;
        setup.replace(&inside, &games_folder);
        // Also if it is not the default one.
        setup.games.choose_folder(inside.clone(), None).unwrap();
        refused(&setup).await;
        setup.games.remove_folder(&inside).unwrap();

        #[cfg(unix)]
        {
            let moved = setup.root.join("moved");
            fs::rename(&folder, &moved).unwrap();
            std::os::unix::fs::symlink(&moved, &folder).unwrap();
            refused(&setup).await;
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
        let games = Games::load(
            Path::new("nowhere"),
            Arc::new(Downloads::load(Path::new("nowhere"))),
            || {},
        );
        assert!(games.choose_folder("games".into(), None).is_err());
        assert_eq!(games.folder(), None);
    }

    /// The games folders with the number of their games, as the window gets them.
    fn folders(setup: &Setup) -> Vec<(PathBuf, usize)> {
        let folders = setup.games.overview().folders.into_iter();
        folders.map(|f| (f.path, f.games)).collect()
    }

    /// Setup with a second games folder and a game to install.
    async fn with_two_folders() -> (Setup, PathBuf) {
        let setup = Setup::new().await;
        setup.package("v1", false, &[("a.txt", b"eins")]);
        let second = setup.root.join("second");
        setup.games.choose_folder(second.clone(), None).unwrap();
        (setup, second)
    }

    async fn install_into(setup: &Setup, id: &str, title: &str, folder: &Path) {
        let games = &setup.games;
        games.prepare(id, title, None, Some(folder.into())).unwrap();
        games.install(&setup.connection, id).await;
    }

    #[test]
    fn the_one_folder_of_an_older_client_becomes_the_list() {
        let root = std::env::temp_dir().join(format!("archieve-{}-older", std::process::id()));
        fs::create_dir_all(&root).unwrap();
        let (one, two) = (root.join("one"), root.join("two"));
        let load = |saved: serde_json::Value| {
            fs::write(root.join("games.json"), saved.to_string()).unwrap();
            let games = Games::load(&root, Arc::new(Downloads::load(&root)), || {});
            games.current()
        };

        let old = serde_json::json!({
            "folder": one,
            "games": [],
            "pending": [{ "id": "a1", "title": "Alt", "version": null }],
        });
        let saved = load(old);
        assert_eq!(saved.folder.as_ref(), Some(&one));
        assert_eq!(saved.folders, std::slice::from_ref(&one));
        assert_eq!(saved.pending[0].folder, one);

        let saved = load(serde_json::json!({ "folder": one, "folders": [two, "games", two] }));
        assert_eq!(saved.folder.as_ref(), Some(&one));
        assert_eq!(saved.folders, [one.clone(), two.clone()]);

        let saved = load(serde_json::json!({ "folder": "games", "folders": [two] }));
        assert_eq!(saved.folder.as_ref(), Some(&two));
        assert_eq!(saved.folders, [two]);

        let saved = load(serde_json::json!({}));
        assert_eq!((saved.folder, saved.folders.len()), (None, 0));
        fs::remove_dir_all(root).unwrap();
    }

    #[tokio::test]
    async fn a_game_can_go_into_another_folder() {
        let (mut setup, second) = with_two_folders().await;
        assert_eq!(setup.games.folder().as_ref(), Some(&setup.folder));
        install_into(&setup, ID, "Zweit", &second).await;
        setup.assert_ready(ID);
        assert_eq!(fs::read(second.join("Zweit/a.txt")).unwrap(), b"eins");
        assert!(!setup.folder.join("Zweit").exists());
        assert_eq!(
            folders(&setup),
            [(setup.folder.clone(), 0), (second.clone(), 1)]
        );

        setup.restart();
        setup.assert_ready(ID);
        setup.games.uninstall(ID).await.unwrap();
        assert!(!second.join("Zweit").exists());
        assert!(second.is_dir());
        assert_eq!(folders(&setup)[1], (second, 0));
    }

    #[tokio::test]
    async fn another_default_only_changes_where_new_games_go() {
        let (setup, second) = with_two_folders().await;
        setup.install(ID, "Erst").await;
        setup.games.set_default_folder(&second).unwrap();
        assert_eq!(setup.games.overview().folder.as_ref(), Some(&second));
        setup.install("b2", "Dann").await;
        setup.assert_ready(ID);
        setup.assert_ready("b2");
        assert_eq!(setup.read("Erst/a.txt"), "eins");
        assert!(second.join("Dann/a.txt").is_file());
        assert_eq!(folders(&setup), [(setup.folder.clone(), 1), (second, 1)]);
        let error = setup.games.set_default_folder(&setup.root).unwrap_err();
        assert_eq!(error, NOT_LISTED);
    }

    #[tokio::test]
    async fn removing_or_replacing_a_folder_keeps_its_games() {
        let (mut setup, second) = with_two_folders().await;
        install_into(&setup, ID, "Fertig", &second).await;
        // A download that breaks off.
        setup.remote.lock().unwrap().then = Some(404);
        setup.remote.lock().unwrap().break_at = Some(1);
        install_into(&setup, "b2", "Halb", &second).await;
        assert_eq!(setup.shown("b2").unwrap().status, Status::Failed);
        assert_eq!(folders(&setup)[1].1, 2);

        setup.games.remove_folder(&second).unwrap();
        assert!(second.join("Fertig/a.txt").is_file());
        assert!(second.join(WORKSHOP).join("b2").is_dir());
        assert_eq!(folders(&setup), [(setup.folder.clone(), 0)]);
        setup.restart();
        setup.assert_ready(ID);

        // It continues where it was, whichever folder is asked for now.
        setup.remote.lock().unwrap().then = None;
        install_into(&setup, "b2", "Halb", &setup.folder).await;
        setup.assert_ready("b2");
        assert!(second.join("Halb/a.txt").is_file());
        assert!(!setup.folder.join("Halb").exists());

        let third = setup.root.join("third");
        setup.replace(&setup.folder.clone(), &third);
        assert_eq!(setup.games.folder().as_ref(), Some(&third));
        setup.games.uninstall(ID).await.unwrap();
        assert!(!second.join("Fertig").exists());
        assert!(second.join("Halb/a.txt").is_file());
    }

    #[tokio::test]
    async fn one_folder_has_to_stay() {
        let (setup, second) = with_two_folders().await;
        setup.games.remove_folder(&setup.folder).unwrap();
        // The remaining one takes over.
        assert_eq!(setup.games.folder().as_ref(), Some(&second));
        let error = setup.games.remove_folder(&second).unwrap_err();
        assert!(error.contains("mindestens"), "{error}");
        assert_eq!(folders(&setup), [(second, 0)]);
        let error = setup.games.remove_folder(&setup.folder).unwrap_err();
        assert_eq!(error, NOT_LISTED);
    }

    #[tokio::test]
    async fn there_is_one_folder_per_drive() {
        let mut setup = Setup::new().await;
        // Here, folders next to each other count as one drive.
        Arc::get_mut(&mut setup.games).unwrap().same_drive = |a, b| a.parent() == b.parent();
        let other = setup.root.join("d/one");
        setup.games.choose_folder(other.clone(), None).unwrap();
        let listed = [(setup.folder.clone(), 0), (other.clone(), 0)];

        let refused = setup.root.join("d/two");
        for replacing in [None, Some(setup.folder.as_path())] {
            let error = setup
                .games
                .choose_folder(refused.clone(), replacing)
                .unwrap_err();
            assert!(error.starts_with("Auf diesem Laufwerk"), "{error}");
            assert!(error.contains(&other.display().to_string()), "{error}");
            assert!(!refused.exists());
        }
        let error = setup.games.choose_folder(other.clone(), None).unwrap_err();
        assert!(error.contains("schon eingetragen"), "{error}");
        let error = setup
            .games
            .choose_folder(refused.clone(), Some(&setup.root))
            .unwrap_err();
        assert_eq!(error, NOT_LISTED);
        assert!(!refused.exists());
        setup
            .games
            .choose_folder(other.clone(), Some(&other))
            .unwrap();
        assert_eq!(folders(&setup), listed);

        // On the drive of the one it replaces.
        setup
            .games
            .choose_folder(refused.clone(), Some(&other))
            .unwrap();
        assert_eq!(folders(&setup)[1].0, refused);
        assert_eq!(setup.games.folder().as_ref(), Some(&setup.folder));
    }

    #[tokio::test]
    async fn a_folder_is_only_replaced_on_its_own_drive() {
        let mut setup = Setup::new().await;
        Arc::get_mut(&mut setup.games).unwrap().same_drive = |a, b| a.parent() == b.parent();
        let other = setup.root.join("d/games");
        let error = setup
            .games
            .choose_folder(other.clone(), Some(&setup.folder))
            .unwrap_err();
        assert!(error.contains("anderen Laufwerk"), "{error}");
        assert!(!setup.root.join("d").exists());
        assert_eq!(folders(&setup), [(setup.folder.clone(), 0)]);
        assert_eq!(setup.games.folder().as_ref(), Some(&setup.folder));
    }

    #[tokio::test]
    async fn only_drives_without_a_games_folder_are_offered() {
        let mut setup = Setup::new().await;
        let games = Arc::get_mut(&mut setup.games).unwrap();
        // Here, a drive holds the folders whose parent is named like its root.
        games.same_drive = |root, folder| root.file_name() == folder.parent().unwrap().file_name();
        games.drives = || {
            let drive = |root: &str| Drive {
                root: root.into(),
                name: None,
                folder: Path::new(root).join("Archieve"),
                free: 1,
                total: 2,
            };
            vec![drive("/a"), drive("/b")]
        };
        let free = |setup: &Setup| -> Vec<PathBuf> {
            let drives = setup.games.free_drives().into_iter();
            drives.map(|d| d.root).collect()
        };
        assert_eq!(free(&setup), [Path::new("/a"), Path::new("/b")]);
        let folder = setup.root.join("a/games");
        setup.games.choose_folder(folder.clone(), None).unwrap();
        assert_eq!(free(&setup), [Path::new("/b")]);
        setup.games.remove_folder(&folder).unwrap();
        assert_eq!(free(&setup), [Path::new("/a"), Path::new("/b")]);
    }

    #[tokio::test]
    async fn games_only_go_into_listed_folders() {
        let mut setup = Setup::new().await;
        Arc::get_mut(&mut setup.games).unwrap().free_space = |_| Ok(7);
        let unlisted = setup.root.join("unlisted");
        let error = setup
            .games
            .prepare(ID, "Fremd", None, Some(unlisted.clone()))
            .unwrap_err();
        assert_eq!(error, NOT_LISTED);
        assert!(setup.shown(ID).is_none());
        assert_eq!(setup.games.space_of(&setup.folder), Some(7));
        assert_eq!(setup.games.space_of(&unlisted), None);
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

    /// Starts the entry, waits for its end, and returns what the script was given.
    #[cfg(unix)]
    async fn run(setup: &Setup, entry: Option<(&str, Option<&str>)>) -> String {
        let entry = entry.map(|(path, arguments)| Choice {
            path: path.into(),
            arguments: arguments.map(Into::into),
        });
        setup.games.start(ID, entry).unwrap();
        for _ in 0..500 {
            if setup.shown(ID).unwrap().status == Status::Ready {
                break;
            }
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
        setup.assert_ready(ID);
        setup.read("Start/args")
    }

    #[cfg(unix)]
    #[tokio::test]
    async fn entries_start_with_their_arguments() {
        let setup = Setup::new().await;
        fs::create_dir_all(&setup.folder).unwrap();
        fs::write(setup.folder.join("x.sh"), "").unwrap();
        let script = b"#!/bin/sh\nprintf '%s;' \"${0##*/}\" \"$@\" > args\n";
        setup.package("v1", false, &[("game.sh", script), ("editor.sh", script)]);
        setup.remote.lock().unwrap().start_entries = entries(&[
            ("../x.sh", None),
            ("/bin/sh", None),
            ("fehlt.sh", None),
            ("./game.sh", Some("-w 'two words' $HOME")),
            ("editor.sh", None),
            ("game.sh", Some("-addon")),
        ]);
        setup.install(ID, "Start").await;
        setup.assert_ready(ID);
        let shown = setup.shown(ID).unwrap();
        assert_eq!(paths(&shown), ["game.sh", "editor.sh", "game.sh"]);
        assert_eq!(shown.program.as_deref(), Some("game.sh"));
        let main = "game.sh;-w;two words;$HOME;";
        assert_eq!(run(&setup, None).await, main);
        assert_eq!(run(&setup, Some(("editor.sh", None))).await, "editor.sh;");
        let addon = Some(("game.sh", Some("-addon")));
        assert_eq!(run(&setup, addon).await, "game.sh;-addon;");

        for (path, arguments) in [
            ("game.sh", Some("-cheat")),
            ("game.sh", None),
            ("editor.sh", Some("-addon")),
            ("/bin/sh", None),
        ] {
            let entry = Choice {
                path: path.into(),
                arguments: arguments.map(Into::into),
            };
            let error = setup.games.start(ID, Some(entry)).unwrap_err();
            assert_eq!(error, "Diesen Eintrag gibt es nicht mehr.");
        }

        // Chosen by hand, it takes the arguments of its entry.
        setup.games.choose_program(ID, "editor.sh").unwrap();
        assert_eq!(run(&setup, None).await, "editor.sh;");
        assert!(setup.games.game(ID).unwrap().by_hand);
        setup.games.choose_program(ID, "game.sh").unwrap();
        assert_eq!(run(&setup, None).await, main);
        assert!(!setup.games.game(ID).unwrap().by_hand);
    }

    #[tokio::test]
    async fn refreshing_follows_the_server_but_not_over_the_user() {
        let mut setup = Setup::new().await;
        let files: &[(&str, &[u8])] = &[("a.exe", b""), ("b.exe", b""), ("c.exe", b"")];
        setup.package("v1", false, files);
        setup.remote.lock().unwrap().start_entries = entries(&[("a.exe", None)]);
        setup.install(ID, "Start").await;
        setup.assert_ready(ID);
        let count = Arc::new(AtomicU32::new(0));
        let counted = count.clone();
        Arc::get_mut(&mut setup.games).unwrap().changed = Box::new(move || {
            counted.fetch_add(1, Ordering::Relaxed);
        });
        let refresh = async |setup: &Setup| {
            let refreshed = setup.games.refresh_starts(&setup.connection, ID).await;
            refreshed.unwrap();
            setup.shown(ID).unwrap()
        };

        refresh(&setup).await;
        assert_eq!(count.load(Ordering::Relaxed), 0);
        setup.remote.lock().unwrap().start_entries =
            entries(&[("b.exe", Some("-x")), ("a.exe", None)]);
        let shown = refresh(&setup).await;
        assert_eq!(paths(&shown), ["b.exe", "a.exe"]);
        assert_eq!(shown.program.as_deref(), Some("b.exe"));
        assert_eq!(count.load(Ordering::Relaxed), 1);

        // Without an answer, nothing is lost.
        setup.remote.lock().unwrap().no_page = true;
        let shown = refresh(&setup).await;
        assert_eq!(paths(&shown), ["b.exe", "a.exe"]);
        let nowhere = Connection::load(setup.root.join("nowhere.json"));
        setup.games.refresh_starts(&nowhere, ID).await.unwrap();
        assert_eq!(setup.shown(ID).unwrap().entries, shown.entries);
        assert_eq!(count.load(Ordering::Relaxed), 1);
        setup.remote.lock().unwrap().no_page = false;

        // Nor while the game is being changed.
        setup.games.busy.lock().unwrap().changing.insert(ID.into());
        setup.remote.lock().unwrap().start_entries = entries(&[("c.exe", None)]);
        assert_eq!(refresh(&setup).await.program.as_deref(), Some("b.exe"));
        setup.games.busy.lock().unwrap().changing.clear();

        setup.games.choose_program(ID, "a.exe").unwrap();
        let shown = refresh(&setup).await;
        assert_eq!(paths(&shown), ["c.exe"]);
        assert_eq!(shown.program.as_deref(), Some("a.exe"));

        // Until the chosen file is gone.
        fs::remove_file(setup.folder.join("Start/a.exe")).unwrap();
        assert_eq!(refresh(&setup).await.program.as_deref(), Some("c.exe"));
        assert!(!setup.games.game(ID).unwrap().by_hand);

        // An older server names one file.
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.start_entries = None;
            remote.start_file = Some("b.exe".into());
        }
        let shown = refresh(&setup).await;
        assert_eq!(paths(&shown), ["b.exe"]);
        assert_eq!(shown.program.as_deref(), Some("b.exe"));
    }

    #[tokio::test]
    async fn games_of_an_older_client_have_no_entries() {
        let mut setup = Setup::new().await;
        setup.package("v1", false, &[("a.sh", b""), ("b.sh", b"")]);
        setup.install(ID, "Alt").await;
        let file = setup.games.file.clone();
        let mut saved: serde_json::Value =
            serde_json::from_slice(&fs::read(&file).unwrap()).unwrap();
        let game = saved["games"][0].as_object_mut().unwrap();
        game.remove("entries");
        game.remove("by_hand");
        game["program"] = "b.sh".into();
        fs::write(&file, saved.to_string()).unwrap();
        setup.restart();
        setup.assert_ready(ID);
        let shown = setup.shown(ID).unwrap();
        assert_eq!(shown.program.as_deref(), Some("b.sh"));
        assert!(shown.entries.is_empty());
        assert!(!setup.folder.join(".archieve/games.json.damaged").exists());
    }

    #[tokio::test]
    async fn the_client_is_idle_only_without_anything_going_on() {
        let setup = Setup::new().await;
        assert!(setup.games.occupied().is_none());
        let mut job = Job::new();
        for status in [
            Status::Waiting,
            Status::Loading,
            Status::Unpacking,
            Status::Applying,
        ] {
            job.status = status;
            setup.games.jobs.lock().unwrap().insert(ID.into(), job);
            assert!(setup.games.occupied().is_some(), "{status:?}");
            job = setup.games.jobs.lock().unwrap().remove(ID).unwrap();
        }
        // A failed one waits for the user, also after a restart.
        job.status = Status::Failed;
        setup.games.jobs.lock().unwrap().insert(ID.into(), job);
        assert!(setup.games.occupied().is_none());
        setup.games.busy.lock().unwrap().running.push(ID.into());
        assert!(setup.games.occupied().is_some());
        setup.games.busy.lock().unwrap().running.clear();
        setup.games.busy.lock().unwrap().changing.insert(ID.into());
        assert!(setup.games.occupied().is_some());
        setup.games.busy.lock().unwrap().changing.clear();
        assert!(setup.games.occupied().is_none());
    }

    fn last_played(setup: &Setup) -> Option<u64> {
        setup.shown(ID).unwrap().last_played
    }

    #[cfg(unix)]
    async fn wait_until_ready(setup: &Setup) {
        for _ in 0..500 {
            if setup.shown(ID).unwrap().status == Status::Ready {
                break;
            }
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
        setup.assert_ready(ID);
    }

    #[cfg(unix)]
    #[tokio::test]
    async fn starting_and_ending_note_when_it_was_played() {
        let mut setup = Setup::new().await;
        let script = b"#!/bin/sh\nwhile [ ! -e stop ]; do sleep 0.05; done\n";
        setup.package("v1", false, &[("run.sh", script)]);
        setup.install(ID, "Lauf").await;
        assert_eq!(last_played(&setup), None);
        setup.games.start(ID, None).unwrap();
        let started = last_played(&setup).unwrap();
        tokio::time::sleep(Duration::from_millis(20)).await;
        fs::write(setup.folder.join("Lauf/stop"), "").unwrap();
        wait_until_ready(&setup).await;
        let ended = last_played(&setup).unwrap();
        assert!(ended > started);

        // Not being able to save does not keep the game from starting.
        let file = setup.games.file.clone();
        let saved = fs::read(&file).unwrap();
        fs::remove_file(&file).unwrap();
        fs::create_dir(&file).unwrap();
        setup.games.start(ID, None).unwrap();
        wait_until_ready(&setup).await;
        fs::remove_dir(&file).unwrap();
        fs::write(&file, saved).unwrap();

        setup.restart();
        assert_eq!(last_played(&setup), Some(ended));
    }

    #[tokio::test]
    async fn when_it_was_played_survives_an_update() {
        let mut setup = Setup::new().await;
        setup.package("v1", false, &[("a.txt", b"eins")]);
        setup.install(ID, "Alt").await;
        setup.games.note_played(ID);
        let played = last_played(&setup);
        assert!(played.is_some());

        setup.package("v2", false, &[("a.txt", b"zwei!")]);
        setup.remote.lock().unwrap().releases = vec![
            ("1.0".into(), vec!["v1".into()], false),
            ("2.0".into(), vec!["v2".into()], true),
        ];
        setup.games.prepare_update(ID, None).unwrap();
        setup.games.install(&setup.connection, ID).await;
        setup.assert_ready(ID);
        assert_eq!(setup.read("Alt/a.txt"), "zwei!");
        setup.restart();
        assert_eq!(last_played(&setup), played);

        // games.json of an older client does not have it.
        let file = setup.games.file.clone();
        let mut saved: serde_json::Value =
            serde_json::from_slice(&fs::read(&file).unwrap()).unwrap();
        saved["games"][0]
            .as_object_mut()
            .unwrap()
            .remove("last_played");
        fs::write(&file, saved.to_string()).unwrap();
        setup.restart();
        setup.assert_ready(ID);
        assert_eq!(last_played(&setup), None);
        let json = serde_json::to_value(setup.shown(ID).unwrap()).unwrap();
        assert_eq!(json.get("lastPlayed"), Some(&serde_json::Value::Null));
    }

    #[tokio::test]
    async fn the_size_of_a_game_counts_what_is_really_in_it() {
        let setup = Setup::new().await;
        setup.package("v1", false, &[("a.txt", b"eins")]);
        assert_eq!(setup.games.size_of(ID), None);
        setup.install(ID, "Gross").await;
        let game = setup.folder.join("Gross");
        let before = setup.games.size_of(ID).unwrap();
        fs::create_dir_all(game.join("sub/deeper")).unwrap();
        fs::write(game.join("sub/deeper/b"), vec![1; 10_000]).unwrap();
        assert_eq!(setup.games.size_of(ID), Some(before + 12_288));

        #[cfg(unix)]
        {
            let outside = setup.root.join("outside");
            fs::create_dir_all(&outside).unwrap();
            fs::write(outside.join("big"), vec![1; 100_000]).unwrap();
            std::os::unix::fs::symlink(&outside, game.join("folder-link")).unwrap();
            std::os::unix::fs::symlink(outside.join("big"), game.join("file-link")).unwrap();
            // Only the two links themselves.
            assert_eq!(setup.games.size_of(ID), Some(before + 12_288 + 2 * 4096));
        }

        let with_links = setup.games.size_of(ID).unwrap();
        let workshop = setup.folder.join(WORKSHOP).join(format!("{ID}-update"));
        fs::create_dir_all(&workshop).unwrap();
        fs::write(workshop.join("c"), "c").unwrap();
        assert_eq!(setup.games.size_of(ID), Some(with_links + 4096));

        fs::remove_dir_all(&game).unwrap();
        assert_eq!(setup.games.size_of(ID), None);

        // An installation on its way has its workshop.
        setup.games.prepare("b2", "Neu", None, None).unwrap();
        assert_eq!(setup.games.size_of("b2"), None);
        let workshop = setup.folder.join(WORKSHOP).join("b2/load");
        fs::create_dir_all(&workshop).unwrap();
        fs::write(workshop.join("part"), "x").unwrap();
        assert_eq!(setup.games.size_of("b2"), Some(4096));
    }

    #[tokio::test]
    async fn games_name_their_folder_and_only_those_have_a_drive() {
        let (setup, second) = with_two_folders().await;
        install_into(&setup, ID, "Zweit", &second).await;
        setup
            .games
            .prepare("b2", "Kommt", None, Some(second.clone()))
            .unwrap();
        assert_eq!(setup.shown(ID).unwrap().folder, second);
        assert_eq!(setup.shown("b2").unwrap().folder, second);
        assert!(setup.games.drive_of(&setup.folder).is_some());

        setup.games.remove_folder(&second).unwrap();
        assert_eq!(setup.shown(ID).unwrap().folder, second);
        assert_eq!(setup.shown("b2").unwrap().folder, second);
        assert!(setup.games.drive_of(&second).is_some());
        assert!(setup.games.drive_of(&setup.root).is_none());
        assert!(setup.games.drive_of(&second.join("Zweit")).is_none());

        // Only the pending one is left there, and then nothing.
        setup.games.uninstall(ID).await.unwrap();
        assert!(setup.games.drive_of(&second).is_some());
        setup.games.cancel("b2");
        setup.games.install(&setup.connection, "b2").await;
        assert!(setup.games.drive_of(&second).is_none());
    }

    #[cfg(unix)]
    #[tokio::test]
    async fn a_started_game_is_running_until_it_ends() {
        let setup = Setup::new().await;
        let script = b"#!/bin/sh\nwhile [ ! -e stop ]; do sleep 0.05; done\n";
        setup.package("v1", false, &[("run.sh", script)]);
        setup.install(ID, "Lauf").await;
        assert!(!setup.games.downloads.paused());
        setup.games.start(ID, None).unwrap();
        assert!(setup.games.downloads.paused());
        assert_eq!(setup.shown(ID).unwrap().status, Status::Running);
        assert!(setup.games.start(ID, None).is_err());
        assert!(setup.games.uninstall(ID).await.is_err());
        fs::write(setup.folder.join("Lauf/stop"), "").unwrap();
        for _ in 0..500 {
            if setup.shown(ID).unwrap().status == Status::Ready {
                break;
            }
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
        setup.assert_ready(ID);
        assert!(!setup.games.downloads.paused());

        // One that does not start pauses nothing.
        fs::write(setup.folder.join("Lauf/run.sh"), "#!/nowhere/sh\n").unwrap();
        assert!(setup.games.start(ID, None).is_err());
        assert!(!setup.games.downloads.paused());

        // A link must not lead out of the game's folder.
        let program = setup.folder.join("Lauf/run.sh");
        fs::remove_file(&program).unwrap();
        std::os::unix::fs::symlink("/bin/true", &program).unwrap();
        assert!(setup.games.start(ID, None).is_err());
    }
}
