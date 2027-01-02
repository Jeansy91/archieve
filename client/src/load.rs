//! Gets the files of a game into the workshop. Archives are unpacked while they are read from the
//! server, so they are never stored, unless the server cannot send parts of a file.

use std::{
    collections::{BTreeMap, BTreeSet, HashMap, HashSet},
    fs::{self, File},
    io::{self, Read, Seek, SeekFrom, Write},
    path::{Path, PathBuf},
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering},
    },
    time::{Duration, Instant},
};

use reqwest::{Response, StatusCode, header};
use serde::{Deserialize, Serialize};
use tokio::{runtime::Handle, sync::watch, task::JoinHandle};
use url::form_urlencoded;
use zstd::{
    stream::raw::{Decoder, Operation},
    zstd_safe::DParameter,
};

use super::{
    Games, SYSTEM, StartEntry, Status, Wanted, blocking, clash, not_written, remove,
    update::{self, Old},
};
use crate::{
    connection::{Connection, UNREACHABLE, write_json},
    downloads::Downloads,
    remote::{CHANGED, Remote},
    unpack::{self, Checkpoint, Content, Entry, STOPPED, Steps, inside, relative},
};

/// In the workshop, says how far the game is written.
const PROGRESS: &str = "progress.json";
const OUT_OF_MEMORY: &str = "Zum Entpacken ist zu wenig Arbeitsspeicher frei. Schließe andere Programme und versuche es noch einmal. Große Spiele brauchen bis zu 4 GB.";
const WRONG_CHECKSUM: &str = "Das Spiel lässt sich nicht entpacken: Die Prüfsumme stimmt nicht. Versuche es noch einmal. Hilft das nicht, ist das Archiv auf dem Server beschädigt.";
const WRONG_NAMES: &str = "Der Server nennt ungültige Dateinamen.";
/// The largest window of a compressed answer, as a power of two. It is held in memory.
const LARGEST_WINDOW: u32 = 27;
/// Files take whole clusters on the disk.
const CLUSTER: u64 = 4096;

#[derive(Deserialize)]
struct Offered {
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
    /// Names that this version had before it was renamed on the server.
    #[serde(default)]
    formerly: Vec<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PackageInfo {
    name: String,
    is_archive: bool,
    #[serde(default)]
    version: Option<String>,
    /// The version an incremental update needs. None for a complete one.
    #[serde(default)]
    from: Option<String>,
    #[serde(default)]
    system: String,
    #[serde(default)]
    size: u64,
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

#[derive(Default, Serialize, Deserialize)]
struct Progress {
    /// The first package that is not complete in the game.
    package: usize,
    /// Where to go on in it.
    checkpoint: Checkpoint,
    /// How far its archive was read.
    loaded: u64,
}

/// One package on its way into the game.
struct Step {
    package: Package,
    /// The address of each file, and where it waits if it is stored first.
    sources: Vec<(String, PathBuf)>,
    /// An archive that is unpacked straight from the server. Everything else is stored first.
    remote: Option<Box<Remote>>,
    /// The directory of an archive, once it could be read.
    content: Option<Arc<Content>>,
    /// Every file of it, as far as they are known. For an unpacked package in the order of
    /// `package.files`.
    all: Vec<Entry>,
    /// The files it puts into the game: those of `all` that are not kept.
    written: Vec<Entry>,
    /// It only holds what changed since another version.
    incremental: bool,
}

/// The version, how the game starts, and the packages to load.
type Planned = (Option<String>, Option<Vec<StartEntry>>, Vec<Step>);

/// What was loaded.
pub(super) struct Loaded {
    pub(super) version: Option<String>,
    /// How the game starts according to the server. None if it did not tell.
    pub(super) entries: Option<Vec<StartEntry>>,
    /// Every file of the packages together, written or kept. Later packages win.
    pub(super) files: Vec<Entry>,
    /// What deletion lists name, in lower case.
    pub(super) removed: BTreeSet<String>,
    /// The first package is a whole version.
    pub(super) complete: bool,
}

impl Step {
    fn is_stored(&self) -> bool {
        self.remote.is_none()
    }

    /// The files that have to be loaded, with their place while they are stored.
    fn wanted(&self) -> impl Iterator<Item = (&RemoteFile, &(String, PathBuf))> {
        let files = self.package.files.iter().zip(&self.sources);
        files
            .enumerate()
            .filter(|(index, _)| {
                self.package.is_archive || self.all.get(*index).is_none_or(|e| e.kept.is_none())
            })
            .map(|(_, file)| file)
    }

    fn size(&self) -> u64 {
        self.wanted().map(|(f, _)| f.size).sum()
    }

    /// How much of the stored files is there.
    fn stored(&self) -> u64 {
        self.wanted()
            .map(|(file, (_, target))| size_of(target).min(file.size))
            .sum()
    }

    fn note_written(&mut self) {
        let written = self.all.iter().filter(|e| e.kept.is_none());
        self.written = written.cloned().collect();
    }

    fn know(&mut self, content: Content) {
        self.all = content.all_files().cloned().collect();
        self.written = content.files().cloned().collect();
        self.content = Some(Arc::new(content));
    }
}

enum Trouble {
    /// What is there does not fit the checkpoint, so it has to be written anew.
    Checkpoint,
    Text(String),
}

impl From<String> for Trouble {
    fn from(text: String) -> Self {
        Self::Text(text)
    }
}

/// Notes how far an archive got.
struct Saver {
    file: PathBuf,
    package: usize,
    size: u64,
    /// The largest position so far, which `done` already counts.
    loaded: u64,
    done: Arc<AtomicU64>,
    stop: watch::Receiver<bool>,
}

impl Saver {
    fn count(&mut self, position: u64) {
        let position = position.min(self.size);
        // Going on reads some things again, which must not count twice.
        if position > self.loaded {
            self.done
                .fetch_add(position - self.loaded, Ordering::Relaxed);
            self.loaded = position;
        }
    }
}

impl Steps for Saver {
    fn progress(&mut self, packed: u64) -> bool {
        self.count(packed);
        !*self.stop.borrow()
    }

    fn save(&mut self, checkpoint: &Checkpoint) -> io::Result<()> {
        let progress = Progress {
            package: self.package,
            checkpoint: checkpoint.clone(),
            loaded: self.loaded,
        };
        write_json(&self.file, &progress)
    }
}

impl Games {
    /// Writes the game into `game`. For an update of `old`, only what it does not have yet.
    /// Returns None if `old` is up to date.
    pub(super) async fn load_game(
        &self,
        connection: &Connection,
        wanted: &Wanted,
        workshop: &Path,
        game: &Path,
        mut stop: watch::Receiver<bool>,
        old: Option<Arc<Old>>,
    ) -> Result<Option<Loaded>, String> {
        // Not even asked for while a game runs, so it stays waiting.
        tokio::select! {
            biased;
            _ = stop.wait_for(|stop| *stop) => return Err(STOPPED.into()),
            _ = self.downloads.resumed() => {}
        }
        let planned = tokio::select! {
            planned = self.plan(connection, wanted, workshop, old.as_deref()) => planned,
            _ = stop.wait_for(|stop| *stop) => Err(STOPPED.into()),
        };
        let Some((version, entries, mut steps)) = planned? else {
            return Ok(None);
        };
        for (index, step) in steps.iter_mut().enumerate() {
            if !step.package.is_archive {
                continue;
            }
            open_archive(connection, &self.downloads, step, workshop, &stop).await?;
            let folder = package_folder(workshop, index);
            // Older versions of the client stored every archive.
            if !step.is_stored() {
                if folder.exists() {
                    remove(&folder).map_err(|e| not_written(&e))?;
                }
            } else if size_of(&step.sources[0].1) == step.package.files[0].size {
                open_stored(step, workshop).await?;
            }
        }

        if let Some(old) = old {
            let comparing = blocking(move || {
                keep(&mut steps, &old);
                Ok(steps)
            });
            // Checksums of large files take a while. Comparing only reads, so it may just go on.
            steps = tokio::select! {
                steps = comparing => steps.map_err(|e| damaged(&e))?,
                _ = stop.wait_for(|stop| *stop) => return Err(STOPPED.into()),
            };
        }

        let (mut steps, mut progress) = resume(steps, workshop, game).await?;
        self.check_space(workshop, &steps, progress.package)?;
        let mut again = false;
        loop {
            let filled = self.fill(
                connection, &wanted.id, workshop, game, &mut steps, &progress, &stop,
            );
            match filled.await {
                Ok(()) => return Ok(Some(loaded(version, entries, &steps, workshop))),
                Err(Trouble::Text(text)) => return Err(text),
                Err(Trouble::Checkpoint) => {
                    start_anew(workshop, game)?;
                    if again {
                        return Err(damaged(&io::Error::other("checkpoint")));
                    }
                    again = true;
                    progress = Progress::default();
                }
            }
        }
    }

    /// What there is to load. What an earlier attempt left is removed if it is of no use.
    async fn plan(
        &self,
        connection: &Connection,
        wanted: &Wanted,
        workshop: &Path,
        old: Option<&Old>,
    ) -> Result<Option<Planned>, String> {
        let address = format!("/api/games/{}", wanted.id);
        // An update leaves the picture of the game as it is.
        let cover = old.is_none();
        let entries = self
            .load_page(connection, &wanted.id, &address, cover)
            .await;
        let offered: Offered = connection.read(&format!("{address}/versions")).await?;
        let wanted_version = current_name(&offered.versions, wanted.version.as_deref());
        let installed = old.map(|old| current_name(&offered.versions, old.version.as_deref()));
        let version = offered
            .versions
            .into_iter()
            .find(|v| {
                v.system == SYSTEM
                    && match &wanted_version {
                        Some(_) if old.is_none() => v.version == wanted_version,
                        _ => v.is_newest,
                    }
            })
            .ok_or(match old {
                None => "Dieses Spiel lässt sich auf diesem Computer noch nicht installieren.",
                Some(_) => "Für dieses Spiel gibt es auf diesem Computer kein Update.",
            })?;
        let names = match installed {
            None => version.packages,
            Some(installed) if update::same_version(&installed, &version.version) => {
                return Ok(None);
            }
            Some(installed) => route(
                installed.as_deref(),
                version.version.as_deref(),
                version.packages,
                &offered.packages,
            ),
        };
        let mut packages = Vec::new();
        let mut incremental = Vec::new();
        for name in names {
            let package = query(&[("package", &name)]);
            let list: FileList = connection
                .read(&format!("{address}/files?{package}"))
                .await?;
            let info = offered.packages.iter().find(|p| p.name == name);
            incremental.push(info.is_some_and(|p| p.from.is_some()));
            packages.push(Package {
                is_archive: info.is_some_and(|p| p.is_archive),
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

        let mut steps = Vec::new();
        for (index, package) in packages.into_iter().enumerate() {
            let folder = package_folder(workshop, index);
            let targets: Option<Vec<PathBuf>> = package
                .files
                .iter()
                .map(|file| inside(&folder, &file.path))
                .collect();
            let targets = targets.ok_or(WRONG_NAMES)?;
            // There, both would be the same file. An archive is a single file.
            if (cfg!(any(windows, target_os = "macos")) && clash(&targets))
                || (package.is_archive && targets.len() != 1)
            {
                return Err(WRONG_NAMES.into());
            }
            let addresses = package.files.iter().map(|file| {
                let path = query(&[("package", &package.name), ("path", &file.path)]);
                format!("{address}/file?{path}")
            });
            let sources = addresses.zip(targets).collect();
            let all: Vec<Entry> = if package.is_archive {
                Vec::new()
            } else {
                let files = package.files.iter();
                files
                    .map(|f| {
                        let path = relative(&f.path).map_err(|_| WRONG_NAMES)?;
                        Ok(Entry::plain(path, f.size, Some(f.version.clone())))
                    })
                    .collect::<Result<_, String>>()?
            };
            steps.push(Step {
                package,
                sources,
                remote: None,
                content: None,
                written: all.clone(),
                all,
                incremental: incremental[index],
            });
        }
        Ok(Some((version.version, entries, steps)))
    }

    /// Fails if the drive has not enough room for what is still to be written.
    fn check_space(&self, workshop: &Path, steps: &[Step], start: usize) -> Result<(), String> {
        let stages: Vec<Stage> = steps
            .iter()
            .enumerate()
            .map(|(index, step)| Stage {
                waiting: if index >= start && step.is_stored() {
                    step.wanted().map(|(f, _)| on_disk(f.size)).sum()
                } else {
                    0
                },
                is_archive: step.package.is_archive,
                files: step
                    .written
                    .iter()
                    .map(|e| (e.path.to_lowercase(), e.size))
                    .collect(),
            })
            .collect();
        let there = usage(&workshop.join("load")) + usage(&workshop.join("game"));
        let needed = peak(&stages).saturating_sub(there);
        match (self.free_space)(workshop) {
            Ok(free) if free < needed => Err(format!(
                "Auf dem Laufwerk fehlen noch {}. {} braucht {}, frei sind {}.",
                format_size(needed - free, true),
                // Only an update has this ending.
                if workshop.to_string_lossy().ends_with("-update") {
                    "Das Update"
                } else {
                    "Das Spiel"
                },
                format_size(needed, true),
                format_size(free, false)
            )),
            // If the system does not tell, writing will show it.
            _ => Ok(()),
        }
    }

    /// Loads and writes everything from `progress` on.
    #[allow(clippy::too_many_arguments)]
    async fn fill(
        &self,
        connection: &Connection,
        id: &str,
        workshop: &Path,
        game: &Path,
        steps: &mut [Step],
        progress: &Progress,
        stop: &watch::Receiver<bool>,
    ) -> Result<(), Trouble> {
        fs::create_dir_all(game).map_err(|e| not_written(&e))?;
        let start = progress.package;
        let total = steps.iter().map(Step::size).sum();
        let there = steps
            .iter()
            .enumerate()
            .map(|(index, step)| match index {
                _ if index < start => step.size(),
                _ if step.is_stored() => step.stored(),
                _ if index == start => progress.loaded.min(step.size()),
                _ => 0,
            })
            .sum();
        let done = self.begin(id, Status::Loading, total, there);

        let mut stopped = stop.clone();
        for step in steps.iter().skip(start).filter(|step| step.is_stored()) {
            // Archives are compressed already.
            let compress = !step.package.is_archive;
            for (file, (path, target)) in step.wanted() {
                tokio::select! {
                    loaded = self.load_file(connection, file, target, path, compress, &done) => loaded?,
                    _ = stopped.wait_for(|stop| *stop) => return Err(STOPPED.to_owned().into()),
                }
            }
        }

        for index in start..steps.len() {
            if *stop.borrow() {
                return Err(STOPPED.to_owned().into());
            }
            let (from, loaded) = if index == start {
                (progress.checkpoint.clone(), progress.loaded)
            } else {
                Default::default()
            };
            let size = steps[index].size();
            let saver = |done, loaded| Saver {
                file: workshop.join(PROGRESS),
                package: index,
                size,
                loaded,
                done,
                stop: stop.clone(),
            };
            let mut stored = None;
            if !steps[index].package.is_archive {
                self.move_files(&steps[index], game).await?;
            } else if let Some(remote) = steps[index].remote.take() {
                let content = known(&steps[index])?;
                let saver = saver(done.clone(), loaded.min(size));
                let (mut remote, result) = self.unpack(remote, content, game, from, saver).await?;
                remote.release();
                let failure = remote
                    .failure()
                    .or_else(|| remote.lacks_ranges().then(|| CHANGED.into()));
                steps[index].remote = Some(remote);
                result.map_err(|e| trouble(e, failure, stop, workshop))?;
            } else {
                if steps[index].content.is_none() {
                    open_stored(&mut steps[index], workshop).await?;
                }
                // Only now it is known how large the game gets.
                self.check_space(workshop, steps, index)?;
                let step = &steps[index];
                let archive = step.sources[0].1.clone();
                let content = known(step)?;
                let unpacked = self.begin(id, Status::Unpacking, size, loaded.min(size));
                let source = File::open(&archive).map_err(|e| not_written(&e))?;
                let saver = saver(unpacked, loaded.min(size));
                let (_, result) = self.unpack(source, content, game, from, saver).await?;
                result.map_err(|e| {
                    // A damaged download would fail again and again.
                    if e.kind() == io::ErrorKind::InvalidData && e.to_string() != "checkpoint" {
                        let _ = fs::remove_file(&archive);
                    }
                    trouble(e, None, stop, workshop)
                })?;
                // The archive goes away, so this is the only note of what it wrote.
                write_json(&listing(workshop, index), &step.written)
                    .map_err(|e| not_written(&e))?;
                self.update(id, |job| {
                    job.status = Status::Loading;
                    job.total = total;
                    job.done = done.clone();
                });
                stored = Some(archive);
            }
            delete_listed(&steps[index], index, workshop, game).await?;
            let next = Progress {
                package: index + 1,
                ..Progress::default()
            };
            write_json(&workshop.join(PROGRESS), &next).map_err(|e| not_written(&e))?;
            if let Some(archive) = stored {
                fs::remove_file(archive).map_err(|e| not_written(&e))?;
            }
        }
        Ok(())
    }

    /// Unpacks an archive from `source`, and gives it back.
    async fn unpack<R: Read + Seek + Send + 'static>(
        &self,
        mut source: R,
        content: Arc<Content>,
        game: &Path,
        from: Checkpoint,
        mut saver: Saver,
    ) -> Result<(R, io::Result<()>), String> {
        let game = game.to_path_buf();
        let work = tokio::task::spawn_blocking(move || {
            let result = content.unpack(&mut source, &game, from, &mut saver);
            if result.is_ok() {
                saver.count(saver.size);
            }
            (source, result)
        });
        self.watch(work).await
    }

    /// Moves the files of an unpacked package from where they were loaded into the game.
    async fn move_files(&self, step: &Step, game: &Path) -> Result<(), String> {
        let moves: Option<Vec<(PathBuf, PathBuf)>> = step
            .wanted()
            .map(|(file, (_, source))| Some((source.clone(), inside(game, &file.path)?)))
            .collect();
        let moves = moves.ok_or(WRONG_NAMES)?;
        let game = game.to_path_buf();
        let work = tokio::task::spawn_blocking(move || {
            for (source, target) in moves {
                fs::create_dir_all(target.parent().unwrap_or(&game))?;
                fs::rename(source, target)?;
            }
            Ok(())
        });
        let moved: io::Result<()> = self.watch(work).await?;
        moved.map_err(|e| damaged(&e))
    }

    /// Waits for the thread, and lets the window look now and then.
    async fn watch<T>(&self, mut work: JoinHandle<T>) -> Result<T, String> {
        loop {
            tokio::select! {
                result = &mut work => return result.map_err(|e| damaged(&io::Error::other(e))),
                _ = tokio::time::sleep(Duration::from_millis(250)) => (self.changed)(),
            }
        }
    }

    /// Goes on where an earlier attempt stopped, and tries again when the connection breaks.
    async fn load_file(
        &self,
        connection: &Connection,
        file: &RemoteFile,
        target: &Path,
        path: &str,
        compress: bool,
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
                tokio::time::sleep(self.pause * (1 << failures)).await;
            }
            self.downloads.resumed().await;
            failures += 1;
            let asked = connection.file(path, size, &file.version, compress);
            let mut response = match asked.await {
                Ok(response) => response,
                Err(None) => continue,
                Err(Some(error)) => return Err(error),
            };
            let answered = response.headers().get(header::ETAG);
            if answered.is_some_and(|answered| answered.as_bytes() != tag.as_bytes()) {
                return Err(CHANGED.into());
            }
            let sent = what_was_sent(&response, size, file.size, compress);
            if size > 0 && matches!(sent, Sent::Whole | Sent::Unclear) {
                // Without a piece of the same version, both halves would not fit together.
                if sent == Sent::Whole && answered.is_none() {
                    return Err(CHANGED.into());
                }
                // The same file, but from the start.
                start_over(&mut output).map_err(|e| not_written(&e))?;
                done.fetch_sub(size, Ordering::Relaxed);
                size = 0;
                // Asking for it from the start is not a failure, the first time.
                if sent == Sent::Unclear && !restarted {
                    failures -= 1;
                }
                restarted = true;
                if sent == Sent::Unclear {
                    continue;
                }
            }
            // A frame ends with its answer, the next one begins where the file ends.
            let mut unzstd = match sent {
                Sent::Compressed => Some(Unzstd::new().map_err(|e| damaged(&e))?),
                _ => None,
            };
            let before = failures;
            // The answer is held while a game runs.
            let mut held = false;
            loop {
                if size != file.size && self.downloads.paused() {
                    held = true;
                    self.downloads.resumed().await;
                }
                let Ok(Some(bytes)) = response.chunk().await else {
                    break;
                };
                let mut input = &bytes[..];
                let there = size;
                let decoded = loop {
                    let (piece, decoded) = match &mut unzstd {
                        Some(unzstd) => unzstd.decode(&mut input),
                        None => (std::mem::take(&mut input), Decoded::All),
                    };
                    if piece.len() as u64 > file.size - size {
                        return Err(CHANGED.into());
                    }
                    output.write_all(piece).map_err(|e| not_written(&e))?;
                    size += piece.len() as u64;
                    done.fetch_add(piece.len() as u64, Ordering::Relaxed);
                    if decoded != Decoded::Some {
                        break decoded;
                    }
                };
                // Otherwise a connection that always breaks would be tried forever.
                if !restarted && size > there {
                    failures = 0;
                }
                if shown.elapsed() > Duration::from_millis(250) {
                    shown = Instant::now();
                    (self.changed)();
                }
                if decoded == Decoded::Invalid {
                    failures = before;
                    break;
                }
                self.downloads.spend(bytes.len()).await;
                if decoded == Decoded::End {
                    break;
                }
            }
            // A server that cut off the answer during a pause did nothing wrong.
            if held {
                failures = 0;
            }
        }
        Ok(())
    }
}

/// What the body of an answer for a file holds.
#[derive(Clone, Copy, PartialEq)]
enum Sent {
    /// The file from where it was asked for.
    Rest,
    /// The same, compressed with zstd.
    Compressed,
    /// The file from the start.
    Whole,
    /// It cannot be told, so it is of no use.
    Unclear,
}

fn what_was_sent(response: &Response, size: u64, file_size: u64, compress: bool) -> Sent {
    let encoding = response.headers().get(header::CONTENT_ENCODING);
    if response.status() == StatusCode::PARTIAL_CONTENT {
        Sent::Rest
    } else if compress && encoding.is_some_and(|e| e == "zstd") {
        Sent::Compressed
    } else if size == 0 || !compress {
        Sent::Whole
    } else {
        // A server that compresses sends the plain rest where that is not worth it.
        match response.content_length() {
            Some(length) if length == file_size - size => Sent::Rest,
            Some(length) if length == file_size => Sent::Whole,
            _ => Sent::Unclear,
        }
    }
}

#[derive(Clone, Copy, PartialEq)]
enum Decoded {
    /// A piece came out, and there may be more.
    Some,
    /// Everything that was there is decoded.
    All,
    /// The frame is complete.
    End,
    Invalid,
}

/// Decodes one zstd frame piece by piece.
struct Unzstd {
    decoder: Decoder<'static>,
    buffer: Vec<u8>,
}

impl Unzstd {
    fn new() -> io::Result<Self> {
        let mut decoder = Decoder::new()?;
        decoder.set_parameter(DParameter::WindowLogMax(LARGEST_WINDOW))?;
        Ok(Self {
            decoder,
            buffer: vec![0; 128 << 10],
        })
    }

    /// Takes from `input`, and gives the next piece.
    fn decode(&mut self, input: &mut &[u8]) -> (&[u8], Decoded) {
        let Ok(status) = self.decoder.run_on_buffers(input, &mut self.buffer) else {
            return (&[], Decoded::Invalid);
        };
        *input = &input[status.bytes_read..];
        let decoded = if status.remaining == 0 {
            Decoded::End
        } else if input.is_empty() && status.bytes_written < self.buffer.len() {
            Decoded::All
        } else {
            Decoded::Some
        };
        (&self.buffer[..status.bytes_written], decoded)
    }
}

/// Reads the directory of an archive from the server. If the server cannot send parts of it,
/// the step stays one that is stored first.
async fn open_archive(
    connection: &Connection,
    downloads: &Arc<Downloads>,
    step: &mut Step,
    workshop: &Path,
    stop: &watch::Receiver<bool>,
) -> Result<(), String> {
    let file = &step.package.files[0];
    let target = connection.target(&step.sources[0].0).ok_or(UNREACHABLE)?;
    let runtime = Handle::current();
    let (stop_, downloads) = (stop.clone(), downloads.clone());
    let mut remote = Remote::new(target, file.size, &file.version, runtime, stop_, downloads);
    let is_zip = is_zip(&file.path);
    let (mut remote, opened) = blocking(move || {
        let opened = unpack::open(&mut remote, is_zip);
        Ok((remote, opened))
    })
    .await
    .map_err(|e| damaged(&e))?;
    match opened {
        Ok(content) => {
            step.know(content);
            // Other archives are read first, and a pause would not reach this one.
            remote.release();
            step.remote = Some(Box::new(remote));
            Ok(())
        }
        Err(_) if remote.lacks_ranges() => Ok(()),
        Err(e) => match trouble(e, remote.failure(), stop, workshop) {
            Trouble::Text(text) => Err(text),
            Trouble::Checkpoint => Err(damaged(&io::Error::other("checkpoint"))),
        },
    }
}

/// Reads the directory of an archive that is stored completely.
async fn open_stored(step: &mut Step, workshop: &Path) -> Result<(), String> {
    let archive = step.sources[0].1.clone();
    let is_zip = is_zip(&step.package.files[0].path);
    let opened = blocking(move || unpack::open(&mut File::open(archive)?, is_zip)).await;
    match opened {
        Ok(content) => {
            step.know(content);
            Ok(())
        }
        Err(e) => {
            if e.kind() == io::ErrorKind::InvalidData {
                let _ = fs::remove_file(&step.sources[0].1);
                let _ = fs::remove_file(workshop.join(PROGRESS));
            }
            Err(damaged(&e))
        }
    }
}

fn known(step: &Step) -> Result<Arc<Content>, String> {
    let content = step.content.clone();
    content.ok_or_else(|| damaged(&io::ErrorKind::InvalidData.into()))
}

/// What the failure of unpacking means.
fn trouble(
    error: io::Error,
    server: Option<String>,
    stop: &watch::Receiver<bool>,
    workshop: &Path,
) -> Trouble {
    if *stop.borrow() {
        return Trouble::Text(STOPPED.into());
    }
    if let Some(text) = server {
        return Trouble::Text(text);
    }
    match error.kind() {
        io::ErrorKind::OutOfMemory => Trouble::Text(OUT_OF_MEMORY.into()),
        io::ErrorKind::InvalidData if error.to_string() == "checkpoint" => Trouble::Checkpoint,
        io::ErrorKind::InvalidData => {
            // So that the next try begins anew.
            let _ = fs::remove_file(workshop.join(PROGRESS));
            if error.to_string().to_lowercase().contains("checksum") {
                Trouble::Text(WRONG_CHECKSUM.into())
            } else {
                Trouble::Text(damaged(&error))
            }
        }
        _ => Trouble::Text(damaged(&error)),
    }
}

/// The name under which the server offers the version `name` now.
fn current_name(versions: &[Version], name: Option<&str>) -> Option<String> {
    let name = name?;
    let lower = name.to_lowercase();
    let is = |other: &String| other.to_lowercase() == lower;
    let mut own = versions.iter().filter(|v| v.system == SYSTEM);
    let renamed = match own.clone().any(|v| v.version.as_ref().is_some_and(is)) {
        true => None,
        false => own.find(|v| v.formerly.iter().any(is)),
    };
    renamed
        .and_then(|v| v.version.clone())
        .or_else(|| Some(name.to_owned()))
}

/// The cheapest way to the target version: the updates from the installed one, or the whole
/// version if that is less to load or there is no such way.
fn route(
    installed: Option<&str>,
    target: Option<&str>,
    complete: Vec<String>,
    packages: &[PackageInfo],
) -> Vec<String> {
    let (Some(installed), Some(target)) = (installed, target) else {
        return complete;
    };
    let (installed, target) = (installed.to_lowercase(), target.to_lowercase());
    // The cost of the cheapest way to each version, and its packages.
    let mut open = HashMap::from([(installed, (0u64, Vec::new()))]);
    let mut visited = HashSet::new();
    while let Some(next) = open
        .iter()
        .filter(|(version, _)| !visited.contains(*version))
        .min_by_key(|(version, (cost, way))| (*cost, way.len(), (*version).clone()))
        .map(|(version, _)| version.clone())
    {
        if next == target {
            let (cost, way) = open.remove(&next).unwrap_or_default();
            let whole = packages.iter().filter(|p| complete.contains(&p.name));
            let whole = whole.fold(0u64, |sum, p| sum.saturating_add(p.size));
            return if cost <= whole { way } else { complete };
        }
        visited.insert(next.clone());
        let (cost, way) = open[&next].clone();
        let updates = packages.iter().filter(|p| {
            p.system == SYSTEM && p.from.as_ref().is_some_and(|f| f.to_lowercase() == next)
        });
        for package in updates {
            let Some(version) = package.version.as_ref().map(|v| v.to_lowercase()) else {
                continue;
            };
            let cost = cost.saturating_add(package.size);
            if open.get(&version).is_none_or(|(known, _)| cost < *known) {
                let mut way = way.clone();
                way.push(package.name.clone());
                open.insert(version, (cost, way));
            }
        }
    }
    complete
}

/// Marks the files that the installed game has already, so that they are neither loaded nor
/// written. Only those that one package brings, as a later one would have to replace them.
fn keep(steps: &mut [Step], old: &Old) {
    // A stored archive is unpacked as a whole, and it is not known yet what it holds.
    if steps.iter().any(|s| s.package.is_archive && s.is_stored()) {
        return;
    }
    let mut count = HashMap::new();
    for entry in steps.iter().flat_map(|s| &s.all) {
        *count.entry(entry.path.to_lowercase()).or_insert(0) += 1;
    }
    let installed = old.installed();
    let mut find = |entry: &Entry| {
        let path = entry.path.to_lowercase();
        (count.get(&path) == Some(&1) && !update::is_reserved(&path))
            .then(|| installed.same(entry))
            .flatten()
    };
    for step in steps {
        if let Some(content) = step.content.as_mut().and_then(Arc::get_mut) {
            content.keep(&mut find);
            step.all = content.all_files().cloned().collect();
        } else {
            for entry in &mut step.all {
                entry.kept = find(entry);
            }
        }
        step.note_written();
    }
}

/// If the package brought a deletion list, notes what it names and removes that and the list
/// from the game. In a complete package, only the list itself.
async fn delete_listed(
    step: &Step,
    index: usize,
    workshop: &Path,
    game: &Path,
) -> Result<(), String> {
    let Some(list) = step.all.iter().find(|e| update::is_deletion_list(&e.path)) else {
        return Ok(());
    };
    let note = deletions(workshop, index);
    let removed = match read_note(&note) {
        Some(removed) => removed,
        None => {
            let own: HashSet<String> = step.all.iter().map(|e| e.path.to_lowercase()).collect();
            let mut removed = Vec::new();
            if step.incremental {
                let bytes = inside(game, &list.path).and_then(|path| fs::read(path).ok());
                let listed = bytes.and_then(|bytes| update::parse_deletions(&bytes));
                let listed = listed.ok_or_else(|| {
                    format!(
                        "Die Löschliste im Paket „{}“ ist ungültig. Es wurde nichts geändert.",
                        step.package.name
                    )
                })?;
                removed.extend(listed.into_iter().filter(|path| !own.contains(path)));
            }
            removed.push(list.path.to_lowercase());
            write_json(&note, &removed).map_err(|e| not_written(&e))?;
            removed
        }
    };
    let game = game.to_path_buf();
    blocking(move || update::remove_files(&game, &removed.into_iter().collect()))
        .await
        .map_err(|e| not_written(&e))
}

fn read_note(path: &Path) -> Option<Vec<String>> {
    serde_json::from_slice(&fs::read(path).ok()?).ok()
}

fn loaded(
    version: Option<String>,
    entries: Option<Vec<StartEntry>>,
    steps: &[Step],
    workshop: &Path,
) -> Loaded {
    let mut files = BTreeMap::new();
    let mut removed = BTreeSet::new();
    for (index, step) in steps.iter().enumerate() {
        for entry in &step.all {
            let path = entry.path.to_lowercase();
            if !update::is_reserved(&path) {
                removed.remove(&path);
                files.insert(path, entry.clone());
            }
        }
        for path in read_note(&deletions(workshop, index)).unwrap_or_default() {
            if !update::is_reserved(&path) {
                files.remove(&path);
                removed.insert(path);
            }
        }
    }
    Loaded {
        version,
        entries,
        files: files.into_values().collect(),
        removed,
        complete: steps.first().is_some_and(|s| !s.incremental),
    }
}

/// Removes what is written of the game, so that it begins anew.
fn start_anew(workshop: &Path, game: &Path) -> Result<(), String> {
    if game.exists() {
        remove(game).map_err(|e| not_written(&e))?;
    }
    for entry in fs::read_dir(workshop).into_iter().flatten().flatten() {
        if entry.file_name().to_string_lossy().starts_with("deleted-") {
            fs::remove_file(entry.path()).map_err(|e| not_written(&e))?;
        }
    }
    match fs::remove_file(workshop.join(PROGRESS)) {
        Err(e) if e.kind() != io::ErrorKind::NotFound => Err(not_written(&e)),
        _ => Ok(()),
    }
}

/// Where an earlier attempt got to, if the files are still as it left them.
async fn resume(
    mut steps: Vec<Step>,
    workshop: &Path,
    game: &Path,
) -> Result<(Vec<Step>, Progress), String> {
    let progress = fs::read(workshop.join(PROGRESS))
        .ok()
        .and_then(|bytes| serde_json::from_slice::<Progress>(&bytes).ok());
    if let Some(progress) = progress {
        // Archives that are gone by now have left a list of their files.
        for (index, step) in steps.iter_mut().enumerate().take(progress.package) {
            if step.package.is_archive && step.content.is_none() {
                step.all = fs::read(listing(workshop, index))
                    .ok()
                    .and_then(|bytes| serde_json::from_slice(&bytes).ok())
                    .unwrap_or_default();
                step.note_written();
            }
        }
        let folder = game.to_path_buf();
        let removed: Vec<Vec<String>> = (0..=progress.package.min(steps.len()))
            .map(|index| read_note(&deletions(workshop, index)).unwrap_or_default())
            .collect();
        let (returned, progress, intact) = blocking(move || {
            let intact = is_complete(&folder, &steps, &progress, &removed);
            Ok((steps, progress, intact))
        })
        .await
        .map_err(|e| damaged(&e))?;
        steps = returned;
        if intact {
            return Ok((steps, progress));
        }
    }
    start_anew(workshop, game)?;
    Ok((steps, Progress::default()))
}

/// Whether everything that `progress` counts as written is still there.
fn is_complete(game: &Path, steps: &[Step], progress: &Progress, removed: &[Vec<String>]) -> bool {
    if progress.package > steps.len() {
        return false;
    }
    // Later ones win.
    let mut files = HashMap::new();
    for (index, step) in steps[..progress.package].iter().enumerate() {
        if step.package.is_archive && step.content.is_none() && step.all.is_empty() {
            return false;
        }
        for entry in &step.written {
            files.insert(entry.path.to_lowercase(), entry);
        }
        for path in removed.get(index).into_iter().flatten() {
            files.remove(path);
        }
    }
    if let Some(step) = steps.get(progress.package) {
        let mut complete = HashSet::new();
        if let Some(content) = &step.content {
            let (done, current) = content.done(&progress.checkpoint);
            for entry in done {
                let path = entry.path.to_lowercase();
                complete.insert(path.clone());
                files.insert(path, entry);
            }
            if let Some((path, length)) = current
                && !inside(game, path).is_some_and(|path| size_of(&path) >= length)
            {
                return false;
            }
        } else if step.package.is_archive && progress.checkpoint != Checkpoint::default() {
            return false;
        }
        // What it has yet to write may be half overwritten already.
        for entry in &step.written {
            let path = entry.path.to_lowercase();
            if !complete.contains(&path) {
                files.remove(&path);
            }
        }
    }
    // A list may have been applied already.
    for path in removed.get(progress.package).into_iter().flatten() {
        files.remove(path);
    }
    unpack::is_intact(game, files.into_values())
}

/// What a package means for the room on the disk.
struct Stage {
    /// Of the files that are stored before they are used.
    waiting: u64,
    is_archive: bool,
    /// Path in lower case, and size.
    files: Vec<(String, u64)>,
}

/// The most room the workshop takes at any time. Unpacked packages are moved into the game, while
/// an archive is there next to what it holds.
fn peak(stages: &[Stage]) -> u64 {
    let mut waiting: u64 = stages.iter().map(|s| s.waiting).sum();
    let mut most = waiting;
    let mut files = HashMap::new();
    let mut written = 0u64;
    for stage in stages {
        for (path, size) in &stage.files {
            let size = on_disk(*size);
            written += size;
            written -= files.insert(path.as_str(), size).unwrap_or(0);
        }
        if !stage.is_archive {
            waiting -= stage.waiting;
        }
        most = most.max(written + waiting);
        if stage.is_archive {
            waiting -= stage.waiting;
        }
    }
    most
}

pub(super) fn on_disk(size: u64) -> u64 {
    size.div_ceil(CLUSTER).saturating_mul(CLUSTER)
}

/// The room that the files in the folder take. Links are not followed.
pub(super) fn usage(folder: &Path) -> u64 {
    let entries = fs::read_dir(folder).into_iter().flatten().flatten();
    entries
        .map(|entry| match entry.metadata() {
            Ok(found) if found.is_dir() => usage(&entry.path()),
            Ok(found) => on_disk(found.len()),
            Err(_) => 0,
        })
        .sum()
}

/// Like `formatSize` of the web interface. `up` rounds up instead of to the nearest.
pub(super) fn format_size(bytes: u64, up: bool) -> String {
    const UNITS: [&str; 5] = ["B", "KB", "MB", "GB", "TB"];
    let mut value = bytes as f64;
    let mut unit = 0;
    while value >= 999.5 && unit < UNITS.len() - 1 {
        value /= 1000.0;
        unit += 1;
    }
    // Three significant digits.
    let decimals = match value {
        100.0.. => 0,
        10.0.. => 1,
        _ => 2,
    };
    let scale = 10f64.powi(decimals);
    let value = if up {
        (value * scale - 1e-6).ceil() / scale
    } else {
        (value * scale).round() / scale
    };
    let mut number = format!("{value:.*}", decimals as usize);
    if number.contains('.') {
        number.truncate(number.trim_end_matches('0').trim_end_matches('.').len());
    }
    format!("{} {}", number.replace('.', ","), UNITS[unit])
}

fn damaged(error: &io::Error) -> String {
    match error.kind() {
        io::ErrorKind::StorageFull | io::ErrorKind::PermissionDenied => not_written(error),
        _ => format!("Das Spiel lässt sich nicht entpacken: {error}"),
    }
}

fn is_zip(name: &str) -> bool {
    let ending = Path::new(name).extension();
    ending.is_some_and(|e| e.eq_ignore_ascii_case("zip"))
}

fn start_over(file: &mut File) -> io::Result<()> {
    file.set_len(0)?;
    file.rewind()
}

fn package_folder(workshop: &Path, index: usize) -> PathBuf {
    workshop.join("load").join(index.to_string())
}

/// Says what the deletion list of a package removed.
fn deletions(workshop: &Path, index: usize) -> PathBuf {
    workshop.join(format!("deleted-{index}.json"))
}

/// Says which files a stored archive has written.
fn listing(workshop: &Path, index: usize) -> PathBuf {
    workshop.join(format!("files-{index}.json"))
}

fn size_of(path: &Path) -> u64 {
    fs::metadata(path).map_or(0, |m| m.len())
}

fn query(values: &[(&str, &str)]) -> String {
    form_urlencoded::Serializer::new(String::new())
        .extend_pairs(values)
        .finish()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        downloads::Settings,
        games::tests::{ID, Setup},
        unpack::tests::zip,
    };
    use std::sync::atomic::AtomicU32;

    const SOLID: &[u8] = include_bytes!("../tests/solid.7z");
    const MIXED: &[u8] = include_bytes!("../tests/mixed.7z");

    /// Bytes that do not compress, so that a ZIP of them is about as large.
    fn noise(mut x: u32, length: usize) -> Vec<u8> {
        (0..length)
            .map(|_| {
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                x as u8
            })
            .collect()
    }

    /// Several entries, and larger than the first request for an archive.
    fn large_zip() -> Vec<u8> {
        zip(&[
            ("a.txt", b"eins"),
            ("b.bin", &noise(1, 1_200_000)),
            ("c.bin", &noise(2, 1_200_000)),
            ("d.txt", b"vier"),
        ])
    }

    /// In the middle of "c.bin".
    const CUT: usize = 1_800_000;

    async fn serving(packages: &[(&str, &[u8])]) -> Setup {
        let setup = Setup::new().await;
        for (name, bytes) in packages {
            setup.package(name, true, &[(name, bytes)]);
        }
        setup
    }

    /// The connection breaks for good at `cut`.
    async fn interrupted(packages: &[(&str, &[u8])], cut: usize) -> Setup {
        let setup = serving(packages).await;
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.cut = Some(cut);
            remote.then = Some(404);
        }
        setup.install(ID, "Spiel").await;
        setup.error();
        assert!(!setup.folder.join("Spiel").exists());
        setup.asked();
        setup
    }

    /// Restarts the client and the server works again.
    async fn go_on(setup: &mut Setup) {
        setup.restart();
        setup.remote.lock().unwrap().then = None;
        setup.install(ID, "Spiel").await;
        setup.assert_ready(ID);
    }

    /// Where the requests for an archive began.
    fn begins(asked: &[(String, Option<String>)], name: &str) -> Vec<u64> {
        asked
            .iter()
            .filter(|(path, _)| path == name)
            .map(|(_, range)| {
                let range = range.as_deref().and_then(|r| r.strip_prefix("bytes="));
                range.map_or(0, |r| r.split('-').next().unwrap().parse().unwrap())
            })
            .collect()
    }

    /// Every file in the folder, but the marker.
    fn tree(folder: &Path) -> BTreeMap<PathBuf, Vec<u8>> {
        let mut found = BTreeMap::new();
        let mut folders = vec![folder.to_path_buf()];
        while let Some(next) = folders.pop() {
            for entry in fs::read_dir(next).into_iter().flatten().flatten() {
                let path = entry.path();
                if path.is_dir() {
                    folders.push(path);
                } else if !entry.file_name().to_string_lossy().starts_with(".archieve") {
                    let relative = path.strip_prefix(folder).unwrap().to_owned();
                    found.insert(relative, fs::read(&path).unwrap());
                }
            }
        }
        found
    }

    /// What installing without any trouble leaves.
    async fn clean(packages: &[(&str, &[u8])]) -> BTreeMap<PathBuf, Vec<u8>> {
        let setup = serving(packages).await;
        setup.install(ID, "Spiel").await;
        setup.assert_ready(ID);
        tree(&setup.folder.join("Spiel"))
    }

    fn progress(setup: &Setup) -> serde_json::Value {
        let bytes = fs::read(setup.workshop().join(PROGRESS)).unwrap();
        serde_json::from_slice(&bytes).unwrap()
    }

    #[tokio::test]
    async fn an_archive_is_never_stored() {
        let archive = large_zip();
        let mut setup = interrupted(&[("v1.zip", &archive)], CUT).await;
        assert!(!setup.workshop().join("load").exists());
        let found = tree(&setup.workshop());
        assert!(found.keys().all(|path| !path.ends_with("v1.zip")));
        let size: usize = found.values().map(Vec::len).sum();
        assert!(size < 2_400_000 + 2000, "{size}");
        go_on(&mut setup).await;
        assert!(!setup.workshop().exists());
    }

    #[tokio::test]
    async fn seven_zip_goes_on_in_the_middle() {
        for (bytes, cut, in_block) in [
            (SOLID, 13_000, true),
            (MIXED, 8_000, true),
            (MIXED, 20_000, false),
        ] {
            let mut setup = interrupted(&[("v1.7z", bytes)], cut).await;
            let noted = progress(&setup);
            assert!(noted["loaded"].as_u64().unwrap() > 32, "{noted}");
            if in_block {
                assert!(!noted["checkpoint"]["part"].is_null(), "{noted}");
            }
            go_on(&mut setup).await;
            let begins = begins(&setup.asked(), "v1.7z");
            // Only the directory is read from the start.
            assert_eq!(begins.iter().filter(|b| **b == 0).count(), 1, "{begins:?}");
            assert!(
                begins.iter().all(|b| *b == 0 || *b > 32),
                "{cut}: {begins:?}"
            );
            let found = tree(&setup.folder.join("Spiel"));
            assert!(found == clean(&[("v1.7z", bytes)]).await, "{cut}");
        }
    }

    #[tokio::test]
    async fn zip_goes_on_with_the_entry_it_was_at() {
        let archive = large_zip();
        let mut setup = interrupted(&[("v1.zip", &archive)], CUT).await;
        go_on(&mut setup).await;
        let begins = begins(&setup.asked(), "v1.zip");
        assert!(begins.iter().all(|b| *b > 1_200_000), "{begins:?}");
        assert!(tree(&setup.folder.join("Spiel")) == clean(&[("v1.zip", &archive)]).await);
    }

    #[tokio::test]
    async fn what_does_not_fit_is_written_anew() {
        let archive = large_zip();
        let expected = clean(&[("v1.zip", &archive)]).await;
        for damage in ["game/a.txt", PROGRESS] {
            let mut setup = interrupted(&[("v1.zip", &archive)], CUT).await;
            fs::write(setup.workshop().join(damage), "EINS").unwrap();
            go_on(&mut setup).await;
            assert!(begins(&setup.asked(), "v1.zip").contains(&0), "{damage}");
            assert!(tree(&setup.folder.join("Spiel")) == expected, "{damage}");
        }
    }

    #[tokio::test]
    async fn a_useless_checkpoint_starts_over_by_itself() {
        let mut setup = interrupted(&[("v1.7z", SOLID)], 13_000).await;
        let mut noted = progress(&setup);
        noted["checkpoint"]["part"]["packed"] = u64::MAX.into();
        fs::write(setup.workshop().join(PROGRESS), noted.to_string()).unwrap();
        go_on(&mut setup).await;
        assert!(tree(&setup.folder.join("Spiel")) == clean(&[("v1.7z", SOLID)]).await);
    }

    #[tokio::test]
    async fn a_chain_goes_on_in_its_update() {
        let base = zip(&[("a.bin", &noise(3, 200_000)), ("keep.txt", b"bleibt")]);
        let update = zip(&[("a.bin", &noise(4, 2_400_000)), ("new.txt", b"neu")]);
        let packages: [(&str, &[u8]); 2] = [("base.zip", &base), ("update.zip", &update)];
        let mut setup = interrupted(&packages, CUT).await;
        assert_eq!(progress(&setup)["package"], 1);
        go_on(&mut setup).await;
        // The base is only looked into.
        assert!(!begins(&setup.asked(), "base.zip").contains(&0));
        assert!(tree(&setup.folder.join("Spiel")) == clean(&packages).await);
    }

    #[tokio::test]
    async fn without_ranges_the_archive_is_loaded_first() {
        let mut setup = serving(&[("v1.7z", SOLID)]).await;
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.whole = true;
            remote.break_at = Some(10_000);
            remote.then = Some(404);
        }
        setup.install(ID, "Spiel").await;
        setup.error();
        let part = setup.workshop().join("load/0/v1.7z");
        assert_eq!(size_of(&part), 10_000);
        go_on(&mut setup).await;
        assert!(tree(&setup.folder.join("Spiel")) == clean(&[("v1.7z", SOLID)]).await);
        assert!(!setup.workshop().exists());
    }

    #[tokio::test]
    async fn a_stored_archive_is_deleted_once_it_is_unpacked() {
        static CHECKS: AtomicU32 = AtomicU32::new(0);
        let base = zip(&[("a.txt", b"eins")]);
        let update = zip(&[("b.txt", b"zwei")]);
        let mut setup = serving(&[("base.zip", &base), ("update.zip", &update)]).await;
        setup.remote.lock().unwrap().whole = true;
        // The drive is full before the second one.
        Arc::get_mut(&mut setup.games).unwrap().free_space = |_| {
            let earlier = CHECKS.fetch_add(1, Ordering::Relaxed);
            Ok(if earlier < 2 { u64::MAX } else { 0 })
        };
        setup.install(ID, "Spiel").await;
        assert!(setup.error().starts_with("Auf dem Laufwerk fehlen noch"));
        assert!(!setup.workshop().join("load/0/base.zip").exists());
        assert!(setup.workshop().join("load/1/update.zip").exists());
        setup.asked();

        go_on(&mut setup).await;
        let asked = setup.asked();
        assert!(
            asked.iter().filter(|(path, _)| path == "base.zip").count() == 1,
            "{asked:?}"
        );
        assert_eq!(setup.read("Spiel/a.txt"), "eins");
        assert_eq!(setup.read("Spiel/b.txt"), "zwei");
    }

    #[tokio::test]
    async fn too_little_space_is_said_before_anything_is_loaded() {
        for is_archive in [false, true] {
            let mut setup = Setup::new().await;
            let archive = large_zip();
            setup.package("v1", is_archive, &[("v1.zip", &archive)]);
            Arc::get_mut(&mut setup.games).unwrap().free_space = |_| Ok(1000);
            setup.install(ID, "Spiel").await;
            let error = setup.error();
            assert!(
                error.starts_with("Auf dem Laufwerk fehlen noch 2,4"),
                "{error}"
            );
            assert!(error.ends_with("frei sind 1 KB."), "{error}");
            assert!(!setup.workshop().join("load").exists());
            assert!(!setup.workshop().join("game").exists());
            // Only the directory of the archive, at its end.
            let begins = begins(&setup.asked(), "v1.zip");
            assert!(begins.iter().all(|b| *b > 2_000_000), "{begins:?}");
            assert!(is_archive || begins.is_empty());
        }
    }

    #[tokio::test]
    async fn a_stored_archive_of_an_older_version_is_removed() {
        let mut setup = serving(&[("v1.7z", SOLID)]).await;
        Arc::get_mut(&mut setup.games).unwrap().free_space = |_| Ok(0);
        setup.install(ID, "Spiel").await;
        let left = setup.workshop().join("load/0");
        fs::create_dir_all(&left).unwrap();
        fs::write(left.join("v1.7z"), SOLID).unwrap();
        setup.install(ID, "Spiel").await;
        setup.error();
        assert!(!left.exists());
    }

    #[tokio::test]
    async fn a_wrong_checksum_begins_anew() {
        let mut archive = large_zip();
        archive[CUT] ^= 1;
        let setup = serving(&[("v1.zip", &archive)]).await;
        for _ in 0..2 {
            setup.install(ID, "Spiel").await;
            assert_eq!(setup.error(), WRONG_CHECKSUM);
            assert!(!setup.workshop().join(PROGRESS).exists());
            assert!(!setup.folder.join("Spiel").exists());
            assert!(begins(&setup.asked(), "v1.zip").contains(&0));
        }
    }

    #[tokio::test]
    async fn cancelling_while_unpacking_removes_the_workshop() {
        let archive = large_zip();
        let setup = serving(&[("v1.zip", &archive)]).await;
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.cut = Some(CUT);
            remote.then = Some(503);
        }
        setup.games.prepare(ID, "Spiel", None, None).unwrap();
        tokio::join!(setup.games.install(&setup.connection, ID), async {
            while setup.shown(ID).is_none_or(|g| g.done < 1_200_000) {
                tokio::time::sleep(Duration::from_millis(10)).await;
            }
            setup.games.cancel(ID);
        });
        assert!(setup.shown(ID).is_none());
        assert!(!setup.workshop().exists());
    }

    /// Shrinks to about half, and takes several blocks of zstd.
    fn text() -> Vec<u8> {
        noise(3, 1_000_000).iter().map(|b| b'a' + b % 16).collect()
    }

    /// A server that compresses, with one unpacked package of one file.
    async fn compressing(bytes: &[u8]) -> Setup {
        let mut setup = Setup::new().await;
        setup.package("v1", false, &[("a.bin", bytes)]);
        setup.remote.lock().unwrap().zstd = true;
        hurry(&mut setup);
        setup
    }

    fn hurry(setup: &mut Setup) {
        Arc::get_mut(&mut setup.games).unwrap().pause = Duration::from_millis(1);
    }

    fn installed(setup: &Setup) -> Vec<u8> {
        fs::read(setup.folder.join("Spiel/a.bin")).unwrap()
    }

    fn asked_from(setup: &Setup) -> Vec<u64> {
        let remote = setup.remote.lock().unwrap();
        remote.compressed.iter().map(|(_, from)| *from).collect()
    }

    #[tokio::test]
    async fn an_unpacked_file_is_sent_compressed() {
        // The second one comes out of few bytes in many pieces.
        for bytes in [text(), vec![0; 5_000_000]] {
            let setup = compressing(&bytes).await;
            setup.install(ID, "Spiel").await;
            setup.assert_ready(ID);
            assert!(installed(&setup) == bytes);
            assert_eq!(asked_from(&setup), [0]);
            let sent = setup.remote.lock().unwrap().sent;
            assert!(sent < bytes.len() * 3 / 4, "{sent}");
        }
    }

    #[tokio::test]
    async fn a_broken_compressed_answer_goes_on_from_what_is_on_disk() {
        let bytes = text();
        let setup = compressing(&bytes).await;
        setup.remote.lock().unwrap().break_at = Some(200_000);
        setup.install(ID, "Spiel").await;
        setup.assert_ready(ID);
        assert!(installed(&setup) == bytes);
        let from = asked_from(&setup);
        assert_eq!(from.len(), 2, "{from:?}");
        assert!(from[1] > 0 && from[1] < bytes.len() as u64, "{from:?}");
        assert_eq!(
            setup.asked()[1].1.as_deref(),
            Some(&*format!("bytes={}-", from[1]))
        );
    }

    #[tokio::test]
    async fn a_compressed_download_goes_on_after_a_restart() {
        let bytes = text();
        let mut setup = compressing(&bytes).await;
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.break_at = Some(200_000);
            remote.then = Some(404);
        }
        setup.install(ID, "Spiel").await;
        setup.error();
        let there = size_of(&setup.workshop().join("load/0/a.bin"));
        assert!(there > 0 && there < bytes.len() as u64, "{there}");
        setup.remote.lock().unwrap().compressed.clear();
        go_on(&mut setup).await;
        assert_eq!(asked_from(&setup), [there]);
        assert!(installed(&setup) == bytes);
    }

    #[tokio::test]
    async fn what_does_not_shrink_comes_as_the_plain_rest() {
        let bytes = noise(4, 100_000);
        let setup = compressing(&bytes).await;
        setup.remote.lock().unwrap().break_at = Some(30_000);
        setup.install(ID, "Spiel").await;
        setup.assert_ready(ID);
        assert!(installed(&setup) == bytes);
        assert_eq!(asked_from(&setup), [0, 30_000]);
        assert_eq!(setup.remote.lock().unwrap().sent, bytes.len());
    }

    #[tokio::test]
    async fn an_older_server_sends_ranges_or_the_whole_file() {
        let bytes = text();
        for whole in [false, true] {
            let setup = compressing(&bytes).await;
            {
                let mut remote = setup.remote.lock().unwrap();
                remote.zstd = false;
                remote.whole = whole;
                remote.break_at = Some(30_000);
            }
            setup.install(ID, "Spiel").await;
            setup.assert_ready(ID);
            assert!(installed(&setup) == bytes, "{whole}");
            assert_eq!(asked_from(&setup), [0, 30_000]);
            assert_eq!(setup.asked()[1].1.as_deref(), Some("bytes=30000-"));
        }
    }

    #[tokio::test]
    async fn a_file_that_changes_is_refused_by_a_compressing_server() {
        let setup = compressing(&text()).await;
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.break_at = Some(200_000);
            remote.change_to = Some(vec![7; 50_000]);
        }
        setup.install(ID, "Spiel").await;
        assert_eq!(setup.error(), CHANGED);
        assert_eq!(asked_from(&setup).len(), 2);
    }

    #[tokio::test]
    async fn an_answer_that_is_not_zstd_is_given_up_on() {
        let setup = compressing(&text()).await;
        setup.remote.lock().unwrap().garbage = true;
        setup.install(ID, "Spiel").await;
        assert_eq!(setup.error(), UNREACHABLE);
        assert_eq!(asked_from(&setup), [0; 6]);
    }

    #[tokio::test]
    async fn archives_are_not_asked_for_compressed() {
        // The second time the archive is stored first.
        for whole in [false, true] {
            let setup = serving(&[("v1.zip", &large_zip())]).await;
            {
                let mut remote = setup.remote.lock().unwrap();
                remote.zstd = true;
                remote.whole = whole;
            }
            setup.install(ID, "Spiel").await;
            setup.assert_ready(ID);
            assert_eq!(asked_from(&setup), [0; 0]);
        }
    }

    #[test]
    fn the_room_for_a_chain_is_its_largest_state() {
        let stage = |waiting: u64, is_archive, files: &[(&str, u64)]| Stage {
            waiting: waiting * CLUSTER,
            is_archive,
            files: files
                .iter()
                .map(|(path, size)| (path.to_string(), size * CLUSTER))
                .collect(),
        };
        let peak = |stages: &[Stage]| peak(stages) / CLUSTER;
        // Later files replace earlier ones.
        let chain = [
            stage(0, true, &[("a", 10), ("b", 5)]),
            stage(0, true, &[("a", 2), ("c", 1)]),
        ];
        assert_eq!(peak(&chain), 15);
        // What is moved does not take its room twice.
        assert_eq!(peak(&[stage(7, false, &[("a", 7)])]), 7);
        let chain = [stage(0, true, &[("a", 10)]), stage(4, false, &[("b", 4)])];
        assert_eq!(peak(&chain), 14);
        // A stored archive is there next to its files.
        assert_eq!(peak(&[stage(3, true, &[("a", 10)])]), 13);
        assert_eq!(on_disk(1), CLUSTER);
    }

    #[test]
    fn sizes_are_written_like_in_the_web_interface() {
        for (bytes, up, text) in [
            (0, false, "0 B"),
            (1, true, "1 B"),
            (1000, false, "1 KB"),
            (67_700_000_000, false, "67,7 GB"),
            (80_000_000_000, true, "80 GB"),
            (12_210_000_000, true, "12,3 GB"),
            (1_001, true, "1,01 KB"),
            (123_400_000, false, "123 MB"),
        ] {
            assert_eq!(format_size(bytes, up), text, "{bytes}");
        }
    }

    #[derive(Clone, Copy, Debug)]
    enum Then {
        TheGameEnds,
        TheSettingIsOff,
        Cancel,
    }

    /// Downloads at this speed, and pauses while a game runs.
    fn allow(setup: &Setup, limit: Option<u64>, pause_while_playing: bool) {
        let settings = Settings {
            limit,
            pause_while_playing,
        };
        setup.games.downloads.set(settings).unwrap();
    }

    async fn wait(milliseconds: u64) {
        tokio::time::sleep(Duration::from_millis(milliseconds)).await;
    }

    fn done(setup: &Setup) -> u64 {
        setup.shown(ID).map_or(0, |g| g.done)
    }

    #[tokio::test]
    async fn an_installation_waits_while_a_game_runs() {
        let setup = serving(&[("v1.zip", &large_zip())]).await;
        setup.games.downloads.set_running(true);
        setup.games.prepare(ID, "Spiel", None, None).unwrap();
        tokio::join!(setup.games.install(&setup.connection, ID), async {
            wait(200).await;
            assert_eq!(setup.shown(ID).unwrap().status, Status::Waiting);
            assert!(setup.games.progress(ID).unwrap().paused);
            assert_eq!(serde_json::json!(setup.games.overview())["paused"], true);
            assert!(setup.asked().is_empty());
            setup.games.downloads.set_running(false);
        });
        setup.assert_ready(ID);
    }

    #[tokio::test]
    async fn cancelling_a_waiting_installation_works_while_paused() {
        let setup = serving(&[("v1.zip", &large_zip())]).await;
        setup.games.downloads.set_running(true);
        setup.games.prepare(ID, "Spiel", None, None).unwrap();
        tokio::join!(setup.games.install(&setup.connection, ID), async {
            wait(50).await;
            setup.games.cancel(ID);
        });
        assert!(setup.shown(ID).is_none());
        assert!(setup.asked().is_empty());
    }

    /// Installs slowly, pauses in the middle, and then does `then`. Returns the requests for
    /// files.
    async fn paused_midway(setup: &Setup, then: Then) -> Vec<(String, Option<String>)> {
        allow(setup, Some(2_000_000), true);
        setup.games.prepare(ID, "Spiel", None, None).unwrap();
        tokio::join!(setup.games.install(&setup.connection, ID), async {
            while done(setup) < 300_000 {
                wait(5).await;
            }
            setup.games.downloads.set_running(true);
            // What had arrived by then is still written once the limit allows it. Such a piece
            // can be large, and it is the last one.
            let before = done(setup);
            let mut there = before;
            loop {
                wait(700).await;
                match done(setup) {
                    now if now == there => break,
                    now => there = now,
                }
                assert!(there - before < 900_000, "{then:?}: {before} to {there}");
            }
            let total = setup.shown(ID).unwrap().total;
            assert!(there < total, "{there} of {total}");
            match then {
                Then::TheGameEnds => setup.games.downloads.set_running(false),
                Then::TheSettingIsOff => allow(setup, Some(2_000_000), false),
                Then::Cancel => setup.games.cancel(ID),
            }
            // Nothing is counted twice on the way.
            while let Some(shown) = setup.shown(ID).filter(|g| g.status == Status::Loading) {
                assert!(shown.done <= shown.total);
                wait(5).await;
            }
        });
        match then {
            Then::Cancel => {
                assert!(setup.shown(ID).is_none());
                assert!(!setup.workshop().exists());
            }
            _ => setup.assert_ready(ID),
        }
        setup.asked()
    }

    #[tokio::test]
    async fn an_unpacked_package_is_paused_midway() {
        let bytes = noise(7, 1_500_000);
        for then in [Then::TheGameEnds, Then::TheSettingIsOff, Then::Cancel] {
            let setup = Setup::new().await;
            setup.package("v1", false, &[("a.bin", &bytes)]);
            let asked = paused_midway(&setup, then).await;
            // The answer was held.
            assert_eq!(asked.len(), 1, "{then:?}");
            if !matches!(then, Then::Cancel) {
                assert!(fs::read(setup.folder.join("Spiel/a.bin")).unwrap() == bytes);
            }
        }
    }

    #[tokio::test]
    async fn an_archive_is_paused_midway() {
        let archive = large_zip();
        let expected = clean(&[("v1.zip", &archive)]).await;
        for then in [Then::TheGameEnds, Then::TheSettingIsOff, Then::Cancel] {
            let setup = serving(&[("v1.zip", &archive)]).await;
            let asked = paused_midway(&setup, then).await;
            if !matches!(then, Then::Cancel) {
                assert!(tree(&setup.folder.join("Spiel")) == expected);
                // It was asked for again from where it was, not from the start.
                let begins = begins(&asked, "v1.zip");
                assert!(begins.last().is_some_and(|&b| b >= 300_000), "{begins:?}");
            }
        }
    }
}
