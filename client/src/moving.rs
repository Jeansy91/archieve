//! Moves installed games to another games folder.
//!
//! The original stays whole and valid until the copy is complete, checked and noted. Whatever is
//! about to happen is noted in games.json first, so that after a crash the game is valid at
//! exactly one noted place, and only what is noted and provably Archieve's gets removed.

use std::{
    collections::HashMap,
    fs::{self, File},
    io::{self, Read, Write},
    path::{Path, PathBuf},
    sync::{
        Arc, MutexGuard,
        atomic::{AtomicBool, AtomicU64, Ordering},
    },
    time::{Duration, Instant, SystemTime},
};

use serde::{Deserialize, Serialize};

use super::{
    Games, Installed, Job, MARKER, Marker, NOT_LISTED, Saved, WORKSHOP, delete, free_folder,
    is_free, load, not_written, owner,
    update::{self, Changing, Crash, check_folder},
};
use crate::{
    awake::Awake,
    connection::{NOT_SAVED, write_json},
};

const RUNNING: &str = "Das Spiel läuft noch. Beende es zuerst.";
const ALREADY: &str = "Dieses Spiel wird schon verschoben.";
const UPDATE_FIRST: &str = "Setze das Update zuerst fort oder verwirf es.";
const THERE: &str = "Das Spiel liegt schon in diesem Ordner.";
/// Room that stays free on the target drive.
const RESERVE: u64 = 100 << 20;
/// Files from this size on get their room first, so that a drive that cannot take them says so.
const LARGE: u64 = (4 << 30) - 1;

/// A game on its way to another folder of the same drive, noted before it is renamed.
#[derive(Clone, PartialEq, Serialize, Deserialize)]
pub(super) struct Renaming {
    pub(super) id: String,
    pub(super) from: PathBuf,
    pub(super) to: PathBuf,
}

/// A copy or an original that is to be removed. It is never the folder of a game.
#[derive(Clone, PartialEq, Serialize, Deserialize)]
pub(super) struct Leftover {
    pub(super) id: String,
    pub(super) path: PathBuf,
}

#[derive(Clone, Copy, PartialEq, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) enum MoveStatus {
    Waiting,
    Moving,
    Failed,
}

/// A move that waits, runs or failed.
pub(super) struct Move {
    pub(super) id: String,
    /// The games folder it goes to.
    to: PathBuf,
    pub(super) status: MoveStatus,
    done: Arc<AtomicU64>,
    total: u64,
    error: Option<String>,
    stop: Arc<AtomicBool>,
}

/// What the window shows of a move.
#[derive(Serialize)]
pub(super) struct Moving {
    to: PathBuf,
    status: MoveStatus,
    done: u64,
    total: u64,
    error: Option<String>,
}

impl Move {
    pub(super) fn shown(&self) -> Moving {
        Moving {
            to: self.to.clone(),
            status: self.status,
            done: self.done.load(Ordering::Relaxed),
            total: self.total,
            error: self.error.clone(),
        }
    }
}

/// Why a move ended early.
enum Halt {
    Cancelled,
    Failed(String),
    /// Only in tests: the client is gone, and nothing is cleaned up.
    Died,
}

impl From<String> for Halt {
    fn from(error: String) -> Self {
        Self::Failed(error)
    }
}

impl From<&str> for Halt {
    fn from(error: &str) -> Self {
        Self::Failed(error.into())
    }
}

fn point(crash: &mut Crash) -> Result<(), Halt> {
    crash.point().map_err(|_| Halt::Died)
}

/// One running move.
struct Run {
    id: String,
    to: PathBuf,
    done: Arc<AtomicU64>,
    stop: Arc<AtomicBool>,
    crash: Crash,
}

impl Run {
    fn check(&self) -> Result<(), Halt> {
        match self.stop.load(Ordering::Relaxed) {
            true => Err(Halt::Cancelled),
            false => Ok(()),
        }
    }
}

impl Games {
    /// Queues the move. `run_moves` then does the work.
    pub fn prepare_move(&self, id: &str, folder: &Path) -> Result<(), String> {
        self.settle_renames();
        let game = self.game(id)?;
        if !self.current().folders.iter().any(|f| f == folder) {
            return Err(NOT_LISTED.into());
        }
        check_target(&game, folder)?;
        // What can already be told about the source.
        check_folder(&game.folder, id)?;
        {
            // Held until the move is noted, so that nothing begins in between.
            let jobs = self.jobs.lock().unwrap();
            let mut moves = self.moves.lock().unwrap();
            if moves
                .iter()
                .any(|m| m.id == id && m.status != MoveStatus::Failed)
            {
                return Err(ALREADY.into());
            }
            self.check_idle(id, &jobs)?;
            let busy = self.busy.lock().unwrap();
            if busy.running.iter().any(|r| r == id) {
                return Err(RUNNING.into());
            }
            if busy.changing.contains(id) {
                return Err("Das Spiel wird gerade aktualisiert oder gelöscht.".into());
            }
            moves.retain(|m| m.id != id);
            moves.push(Move {
                id: id.into(),
                to: folder.into(),
                status: MoveStatus::Waiting,
                done: Arc::default(),
                total: 0,
                error: None,
                stop: Arc::default(),
            });
        }
        Ok(())
    }

    /// No update may be on its way or half done.
    fn check_idle(&self, id: &str, jobs: &HashMap<String, Job>) -> Result<(), String> {
        let saved = self.current();
        let pending = saved.pending.iter().any(|w| w.id == id);
        let unfinished = saved.games.iter().any(|g| g.id == id && g.unfinished);
        match pending || unfinished || jobs.contains_key(id) {
            true => Err(UPDATE_FIRST.into()),
            false => Ok(()),
        }
    }

    /// Stops a move that waits or runs, or dismisses a failed one.
    pub fn cancel_move(&self, id: &str) {
        {
            let mut moves = self.moves.lock().unwrap();
            if let Some(running) = moves
                .iter()
                .find(|m| m.id == id && m.status == MoveStatus::Moving)
            {
                running.stop.store(true, Ordering::Relaxed);
            } else {
                moves.retain(|m| m.id != id);
            }
        }
        (self.changed)();
    }

    pub(super) fn is_moving(&self, id: &str) -> bool {
        let moves = self.moves.lock().unwrap();
        moves
            .iter()
            .any(|m| m.id == id && m.status == MoveStatus::Moving)
    }

    /// Does all waiting moves, one after the other, in the order they were asked for. This
    /// takes long.
    pub fn run_moves(&self) {
        let _turn = self.move_turn.lock().unwrap_or_else(|e| e.into_inner());
        loop {
            let next = (self.moves.lock().unwrap().iter())
                .find(|m| m.status == MoveStatus::Waiting)
                .map(|m| Run {
                    id: m.id.clone(),
                    to: m.to.clone(),
                    done: m.done.clone(),
                    stop: m.stop.clone(),
                    crash: Crash {
                        #[cfg(test)]
                        after: self.crash_after,
                    },
                });
            let Some(mut run) = next else { return };
            let _awake = Awake::new();
            let result = self.run_move(&mut run);
            let mut moves = self.moves.lock().unwrap();
            let own = |m: &Move| Arc::ptr_eq(&m.stop, &run.stop);
            match result {
                Err(Halt::Died) => return,
                Err(Halt::Failed(error)) if !run.stop.load(Ordering::Relaxed) => {
                    if let Some(entry) = moves.iter_mut().find(|m| own(m)) {
                        entry.status = MoveStatus::Failed;
                        entry.error = Some(error);
                    }
                }
                _ => moves.retain(|m| !own(m)),
            }
            drop(moves);
            (self.changed)();
        }
    }

    /// Marks the game as being changed, unless the move was cancelled meanwhile or cannot be
    /// done anymore.
    fn begin_move(&self, run: &Run) -> Result<Changing<'_>, Halt> {
        let jobs = self.jobs.lock().unwrap();
        let mut moves = self.moves.lock().unwrap();
        let entry = (moves.iter_mut())
            .find(|m| Arc::ptr_eq(&m.stop, &run.stop))
            .ok_or(Halt::Cancelled)?;
        self.check_idle(&run.id, &jobs)?;
        let changing = self.mark(
            &run.id,
            RUNNING,
            "Das Spiel wird gerade aktualisiert oder gelöscht.",
        )?;
        entry.status = MoveStatus::Moving;
        Ok(changing)
    }

    fn run_move(&self, run: &mut Run) -> Result<(), Halt> {
        let changing = self.begin_move(run)?;
        (self.changed)();
        self.settle_renames_of_move();
        // An earlier original may still be there.
        self.clear(Some(&run.id), Some(&run.id), &mut run.crash)?;
        let game = self.game(&run.id)?;
        if !self.current().folders.contains(&run.to) {
            return Err(NOT_LISTED.into());
        }
        check_target(&game, &run.to)?;
        check_folder(&game.folder, &run.id)?;
        if !run.to.is_dir() {
            return Err(format!(
                "„{}“ ist nicht erreichbar. Ist das Laufwerk verbunden?",
                run.to.display()
            )
            .into());
        }
        run.check()?;
        let renamed = (self.same_drive)(&game.folder, &run.to) && self.rename_game(run, &game)?;
        if !renamed && let Err(halt) = self.copy_game(run, &game) {
            if !matches!(halt, Halt::Died) {
                // The copy, in whatever state it is.
                self.clear(Some(&run.id), Some(&run.id), &mut run.crash)?;
            }
            return Err(halt);
        }
        // Done: the game can be played, while the original is still being removed.
        self.moves
            .lock()
            .unwrap()
            .retain(|m| !Arc::ptr_eq(&m.stop, &run.stop));
        drop(changing);
        (self.changed)();
        // A cancelled update may have left its workshop next to the original.
        if let Some(workshop) = update::workshop_of(&game.folder, &run.id)
            && !self.current().pending.iter().any(|w| w.id == run.id)
        {
            let _ = super::remove(&workshop);
        }
        if !renamed {
            point(&mut run.crash)?;
            self.clear(Some(&run.id), None, &mut run.crash)?;
        }
        Ok(())
    }

    /// Renames the folder, if that works. False if it has to be copied.
    fn rename_game(&self, run: &mut Run, game: &Installed) -> Result<bool, Halt> {
        let note = Renaming {
            id: run.id.clone(),
            from: game.folder.clone(),
            to: free_folder(&run.to, &game.title),
        };
        point(&mut run.crash)?;
        self.record(|saved| {
            saved.renaming.push(note.clone());
            Ok(())
        })?;
        point(&mut run.crash)?;
        let forget = |games: &Games| {
            let _ = games.change(|saved| saved.renaming.retain(|r| *r != note));
        };
        if let Err(error) = (self.rename_folder)(&note.from, &note.to) {
            forget(self);
            return match error.kind() {
                io::ErrorKind::CrossesDevices => Ok(false),
                _ => Err(format!(
                    "Das Spiel lässt sich nicht verschieben. Läuft es noch? ({error})"
                )
                .into()),
            };
        }
        point(&mut run.crash)?;
        let noted = self.record(|saved| {
            saved.renaming.retain(|r| *r != note);
            relocate(saved, &run.id, &note.from, &note.to)
        });
        if let Err(error) = noted {
            if (self.rename_folder)(&note.to, &note.from).is_ok() {
                forget(self);
                return Err(error.into());
            }
            // It is at the new place, and the note on disk says so.
            let _ = self.change(|saved| {
                let _ = relocate(saved, &run.id, &note.from, &note.to);
            });
        }
        point(&mut run.crash)?;
        Ok(true)
    }

    fn copy_game(&self, run: &mut Run, game: &Installed) -> Result<(), Halt> {
        let source = game.folder.as_path();
        let items = scan(source)?;
        let total: u64 = items.iter().map(Item::size).sum();
        if let Some(entry) = (self.moves.lock().unwrap().iter_mut()).find(|m| m.id == run.id) {
            entry.total = total;
        }
        (self.changed)();
        self.check_room(&run.to, &items)?;
        run.check()?;

        let workshop = run.to.join(WORKSHOP);
        let staging = Leftover {
            id: run.id.clone(),
            path: workshop.join(format!("{}-moving", run.id)),
        };
        point(&mut run.crash)?;
        self.note_leftover(&staging)?;
        point(&mut run.crash)?;
        // One that was not noted anymore.
        if !is_free(&staging.path) {
            self.discard(&staging)?;
        }
        fs::create_dir_all(&workshop).map_err(|e| not_written(&e))?;
        fs::create_dir(&staging.path).map_err(|e| not_written(&e))?;
        point(&mut run.crash)?;
        // First, so that a partial copy is known to be ours.
        let marker = staging.path.join(MARKER);
        write_json(&marker, &Marker { id: run.id.clone() }).map_err(|e| not_written(&e))?;
        update::sync(&marker);
        point(&mut run.crash)?;

        self.copy_items(run, source, &staging.path, &items)?;
        finish_folders(source, &staging.path, &items);
        run.check()?;
        verify(source, &staging.path, &items)?;
        run.check()?;

        let mut attempts = 0;
        let target = loop {
            let target = Leftover {
                id: run.id.clone(),
                path: free_folder(&run.to, &game.title),
            };
            point(&mut run.crash)?;
            self.note_leftover(&target)?;
            point(&mut run.crash)?;
            let mut patience = 20;
            let Err(error) = update::rename(&staging.path, &target.path, &mut patience) else {
                break target;
            };
            let _ = self.change(|saved| saved.leftovers.retain(|l| *l != target));
            attempts += 1;
            let taken = matches!(
                error.kind(),
                io::ErrorKind::AlreadyExists | io::ErrorKind::DirectoryNotEmpty
            );
            if !taken || attempts == 3 {
                return Err(not_written(&error).into());
            }
        };
        sync_folder(&run.to);
        point(&mut run.crash)?;
        let original = Leftover {
            id: run.id.clone(),
            path: game.folder.clone(),
        };
        self.record(|saved| {
            if !saved.folders.contains(&run.to) {
                return Err(NOT_LISTED.into());
            }
            saved.leftovers.retain(|l| *l != staging && *l != target);
            saved.leftovers.push(original.clone());
            relocate(saved, &run.id, &original.path, &target.path)
        })?;
        point(&mut run.crash)?;
        Ok(())
    }

    fn check_room(&self, target: &Path, items: &[Item]) -> Result<(), String> {
        let files = items.iter().map(|i| load::on_disk(i.size()));
        let needed = files.sum::<u64>().saturating_add(RESERVE);
        match (self.free_space)(target) {
            Ok(free) if free < needed => Err(format!(
                "Auf dem Laufwerk fehlen noch {}. Das Spiel braucht {}, frei sind {}.",
                load::format_size(needed - free, true),
                load::format_size(needed, true),
                load::format_size(free, false)
            )),
            // If the system does not tell, writing will show it.
            _ => Ok(()),
        }
    }

    fn copy_items(
        &self,
        run: &mut Run,
        source: &Path,
        staging: &Path,
        items: &[Item],
    ) -> Result<(), Halt> {
        let mut shown = Instant::now();
        for item in items {
            run.check()?;
            let (from, to) = (source.join(&item.path), staging.join(&item.path));
            let name = item.path.display();
            match &item.kind {
                Kind::Folder => fs::create_dir(&to).map_err(|e| not_written(&e))?,
                Kind::Link { target, folder } => {
                    link(target, &to, *folder).map_err(|e| {
                        format!(
                            "Die Verknüpfung „{name}“ lässt sich auf diesem Laufwerk nicht anlegen: {e}"
                        )
                    })?;
                }
                Kind::File { size, modified } => {
                    let failed = |e: io::Error| match e.kind() {
                        io::ErrorKind::FileTooLarge => format!(
                            "„{name}“ ist zu groß für dieses Laufwerk. Bei FAT32 gehen höchstens 4 GB pro Datei."
                        ),
                        _ => not_written(&e),
                    };
                    let unread = |e: io::Error| format!("„{name}“ lässt sich nicht lesen: {e}");
                    let mut reader = File::open(&from).map_err(unread)?;
                    let found = reader.metadata().map_err(unread)?;
                    let mut options = File::options();
                    let mut writer = options
                        .write(true)
                        .create_new(true)
                        .open(&to)
                        .map_err(failed)?;
                    if *size >= LARGE {
                        writer.set_len(*size).map_err(failed)?;
                    }
                    let mut buffer = vec![0; 1 << 20];
                    loop {
                        run.check()?;
                        let length = reader.read(&mut buffer).map_err(unread)?;
                        if length == 0 {
                            break;
                        }
                        writer.write_all(&buffer[..length]).map_err(failed)?;
                        run.done.fetch_add(length as u64, Ordering::Relaxed);
                        if shown.elapsed() >= Duration::from_millis(250) {
                            shown = Instant::now();
                            (self.changed)();
                        }
                    }
                    if let Some(modified) = modified {
                        writer.set_modified(*modified).map_err(failed)?;
                    }
                    keep_permissions(&writer, &found).map_err(failed)?;
                    writer.sync_all().map_err(failed)?;
                    drop(writer);
                    keep_attributes(&found, &to);
                }
            }
            #[cfg(test)]
            if let Some(meanwhile) = &self.meanwhile {
                meanwhile(self, &item.path);
            }
            point(&mut run.crash)?;
        }
        Ok(())
    }

    /// Saves what is about to happen. If that fails, nothing is changed.
    fn record(&self, change: impl FnOnce(&mut Saved) -> Result<(), String>) -> Result<(), String> {
        {
            let mut saved: MutexGuard<'_, Saved> = self.saved.lock().unwrap();
            let before = saved.clone();
            let done = change(&mut saved)
                .and_then(|()| write_json(&self.file, &*saved).map_err(|_| NOT_SAVED.into()));
            if let Err(error) = done {
                *saved = before;
                return Err(error);
            }
        }
        update::sync(&self.file);
        if let Some(folder) = self.file.parent() {
            sync_folder(folder);
        }
        Ok(())
    }

    fn note_leftover(&self, note: &Leftover) -> Result<(), String> {
        self.record(|saved| {
            if !saved.leftovers.contains(note) {
                saved.leftovers.push(note.clone());
            }
            Ok(())
        })
    }

    /// Finishes renamings that a crash cut off, as far as their drive is there.
    pub(super) fn settle_renames(&self) {
        // Held, so that no move notes a renaming meanwhile.
        let moves = self.moves.lock().unwrap();
        let running: Vec<&str> = (moves.iter())
            .filter(|m| m.status == MoveStatus::Moving)
            .map(|m| m.id.as_str())
            .collect();
        let mut saved = self.saved.lock().unwrap();
        if settle(&mut saved, &running) {
            let _ = write_json(&self.file, &*saved);
        }
    }

    /// For the running move itself, before it notes anything.
    fn settle_renames_of_move(&self) {
        let mut saved = self.saved.lock().unwrap();
        if settle(&mut saved, &[]) {
            let _ = write_json(&self.file, &*saved);
        }
    }

    /// Removes what moves left behind, of one game or of all. What cannot be removed now stays
    /// noted. This can take long.
    pub fn clear_leftovers(&self, id: Option<&str>) {
        self.settle_renames();
        let mut crash = Crash {
            #[cfg(test)]
            after: None,
        };
        let _ = self.clear(id, None, &mut crash);
    }

    /// `own` is the game of the move that calls this.
    fn clear(&self, id: Option<&str>, own: Option<&str>, crash: &mut Crash) -> Result<(), Halt> {
        let _tidying = self.tidying.lock().unwrap_or_else(|e| e.into_inner());
        for note in self.current().leftovers {
            if id.is_some_and(|id| note.id != id)
                || (own != Some(note.id.as_str()) && self.is_moving(&note.id))
            {
                continue;
            }
            let saved = self.current();
            // Its installation may just have put it there again.
            if saved.pending.iter().any(|w| !w.update && w.id == note.id) {
                continue;
            }
            let used = (saved.games.iter().map(|g| &g.folder))
                .chain(saved.renaming.iter().flat_map(|r| [&r.from, &r.to]))
                .any(|folder| is_same(folder, &note.path));
            if !used && self.discard(&note).is_err() {
                continue;
            }
            point(crash)?;
            let _ = self.change(|saved| saved.leftovers.retain(|l| *l != note));
        }
        Ok(())
    }

    /// Removes a noted folder, if it is provably ours.
    fn discard(&self, note: &Leftover) -> Result<(), String> {
        let path = note.path.as_path();
        let saved = self.current();
        let mut protected = self.protected(&note.id);
        protected.extend(saved.games.into_iter().map(|g| g.folder));
        protected.extend(saved.renaming.into_iter().flat_map(|r| [r.from, r.to]));
        let parent = path.parent().ok_or(NOT_LISTED)?;
        let staging = parent.file_name().is_some_and(|n| n == WORKSHOP)
            && path.file_name() == Some(format!("{}-moving", note.id).as_ref());
        // An empty mount point looks like a folder without the game.
        if !staging && is_free(path) && is_free(&parent.join(WORKSHOP)) {
            return Err(NOT_LISTED.into());
        }
        // The client died before the marker was there.
        if staging && owner(path).is_none() {
            let _ = fs::remove_file(path.join(MARKER).with_extension("tmp"));
            if fs::remove_dir(path).is_ok() {
                return Ok(());
            }
        }
        if owner(path).as_deref() == Some(&note.id) && !protected.iter().any(|p| is_same(p, path)) {
            allow_writing(path);
        }
        let result = delete(path, &protected, &note.id);
        if staging {
            // Where `delete` put it in between.
            let _ = fs::remove_dir(parent.join(WORKSHOP));
        }
        result
    }
}

/// Notes the new folder of the game.
fn relocate(saved: &mut Saved, id: &str, from: &Path, to: &Path) -> Result<(), String> {
    let game = (saved.games.iter_mut())
        .find(|g| g.id == id && g.folder == from)
        .ok_or("Dieses Spiel ist nicht installiert.")?;
    if let Some(aside) = &game.aside
        && let Ok(inside) = Path::new(aside).strip_prefix(from)
    {
        game.aside = Some(to.join(inside).to_string_lossy().into_owned());
    }
    game.folder = to.into();
    Ok(())
}

/// Looks where a game is whose renaming was noted. True if something changed.
pub(super) fn settle(saved: &mut Saved, running: &[&str]) -> bool {
    let mut changed = false;
    for note in saved.renaming.clone() {
        if running.contains(&note.id.as_str()) {
            continue;
        }
        let there = |folder: &Path| {
            fs::symlink_metadata(folder).is_ok_and(|found| found.is_dir())
                && owner(folder).as_deref() == Some(&note.id)
        };
        let known = (saved.games.iter()).any(|g| g.id == note.id && g.folder == note.from);
        if known && !there(&note.from) {
            if !is_free(&note.from) || !there(&note.to) {
                // The drive may not be connected.
                continue;
            }
            let _ = relocate(saved, &note.id, &note.from, &note.to);
        }
        saved.renaming.retain(|r| *r != note);
        changed = true;
    }
    changed
}

/// Whether both paths name one folder, as far as that can be told.
fn is_same(a: &Path, b: &Path) -> bool {
    a == b || matches!((fs::canonicalize(a), fs::canonicalize(b)), (Ok(a), Ok(b)) if a == b)
}

fn check_target(game: &Installed, folder: &Path) -> Result<(), String> {
    if (game.folder.parent()).is_some_and(|parent| is_same(parent, folder)) {
        return Err(THERE.into());
    }
    // It would be copied into itself.
    let resolved = |path: &Path| fs::canonicalize(path).unwrap_or_else(|_| path.into());
    if resolved(folder).starts_with(resolved(&game.folder)) {
        return Err("Dieser Ordner liegt im Ordner des Spiels.".into());
    }
    Ok(())
}

enum Kind {
    Folder,
    File {
        size: u64,
        modified: Option<SystemTime>,
    },
    Link {
        target: PathBuf,
        folder: bool,
    },
}

/// Something in the folder of a game.
struct Item {
    /// Relative to it.
    path: PathBuf,
    kind: Kind,
}

impl Item {
    fn size(&self) -> u64 {
        match self.kind {
            Kind::File { size, .. } => size,
            _ => 0,
        }
    }
}

/// Everything in the folder, each folder before what it holds, but not the marker in its root.
/// Links are not followed.
fn scan(root: &Path) -> Result<Vec<Item>, String> {
    let mut items = Vec::new();
    let mut folders = vec![PathBuf::new()];
    while let Some(folder) = folders.pop() {
        let unread = |e: io::Error| {
            let shown = root.join(&folder);
            format!("„{}“ lässt sich nicht lesen: {e}", shown.display())
        };
        for entry in fs::read_dir(root.join(&folder)).map_err(unread)? {
            let path = folder.join(entry.map_err(unread)?.file_name());
            if path == Path::new(MARKER) {
                continue;
            }
            let full = root.join(&path);
            let found = fs::symlink_metadata(&full).map_err(unread)?;
            let kind = if found.is_symlink() {
                link_of(&full, &found)?
            } else if found.is_dir() {
                folders.push(path.clone());
                Kind::Folder
            } else if found.is_file() {
                Kind::File {
                    size: found.len(),
                    modified: found.modified().ok(),
                }
            } else {
                return Err(format!(
                    "„{}“ ist keine normale Datei. Das Spiel lässt sich nicht verschieben.",
                    path.display()
                ));
            };
            items.push(Item { path, kind });
        }
    }
    Ok(items)
}

/// Fails unless the copy has all that the source has, and the source is still as it was.
fn verify(source: &Path, copy: &Path, items: &[Item]) -> Result<(), String> {
    let by_path = |items: &[Item]| -> HashMap<PathBuf, (u8, u64, Option<SystemTime>, PathBuf)> {
        let described = items.iter().map(|item| {
            let what = match &item.kind {
                Kind::Folder => (0, 0, None, PathBuf::new()),
                Kind::File { size, modified } => (1, *size, *modified, PathBuf::new()),
                Kind::Link { target, .. } => (2, 0, None, target.clone()),
            };
            (item.path.clone(), what)
        });
        described.collect()
    };
    let before = by_path(items);
    if by_path(&scan(source)?) != before {
        return Err(
            "Dateien des Spiels haben sich beim Kopieren geändert. Versuche es noch einmal.".into(),
        );
    }
    // The times of the copy may be rounded.
    let copied = by_path(&scan(copy)?);
    let same = copied.len() == before.len()
        && before.iter().all(|(path, (kind, size, _, target))| {
            copied
                .get(path)
                .is_some_and(|c| (c.0, c.1, &c.3) == (*kind, *size, target))
        });
    match same {
        true => Ok(()),
        false => Err("Die Kopie ist nicht vollständig. Versuche es noch einmal.".into()),
    }
}

/// Gives the copied folders what the originals have, once nothing is written into them anymore.
fn finish_folders(source: &Path, copy: &Path, items: &[Item]) {
    let folders = items.iter().filter(|i| matches!(i.kind, Kind::Folder));
    // Deepest first, and the folder of the game last.
    let mut paths: Vec<&Path> = folders.map(|i| i.path.as_path()).collect();
    paths.sort_by_key(|p| std::cmp::Reverse(p.components().count()));
    paths.push(Path::new(""));
    for path in paths {
        let Ok(found) = fs::symlink_metadata(source.join(path)) else {
            continue;
        };
        let to = copy.join(path);
        sync_folder(&to);
        #[cfg(unix)]
        let _ = fs::set_permissions(&to, found.permissions());
        keep_attributes(&found, &to);
    }
}

#[cfg(unix)]
fn sync_folder(folder: &Path) {
    // Not every file system can do this.
    let _ = File::open(folder).and_then(|f| f.sync_all());
}

#[cfg(not(unix))]
fn sync_folder(_: &Path) {}

#[cfg(unix)]
fn keep_permissions(file: &File, original: &fs::Metadata) -> io::Result<()> {
    match file.set_permissions(original.permissions()) {
        // FAT has no permissions.
        Err(e)
            if matches!(
                e.kind(),
                io::ErrorKind::PermissionDenied | io::ErrorKind::Unsupported
            ) =>
        {
            Ok(())
        }
        result => result,
    }
}

#[cfg(not(unix))]
fn keep_permissions(_: &File, _: &fs::Metadata) -> io::Result<()> {
    Ok(())
}

#[cfg(windows)]
fn keep_attributes(original: &fs::Metadata, copy: &Path) {
    use std::os::windows::{ffi::OsStrExt, fs::MetadataExt};
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_HIDDEN, FILE_ATTRIBUTE_READONLY, FILE_ATTRIBUTE_SYSTEM, SetFileAttributesW,
    };

    let kept = original.file_attributes()
        & (FILE_ATTRIBUTE_READONLY | FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM);
    if kept == 0 {
        return;
    }
    // Long paths need the prefix, which `canonicalize` adds.
    let Ok(copy) = fs::canonicalize(copy) else {
        return;
    };
    let path: Vec<u16> = copy.as_os_str().encode_wide().chain([0]).collect();
    // SAFETY: the path ends in zero.
    unsafe { SetFileAttributesW(path.as_ptr(), kept) };
}

#[cfg(not(windows))]
fn keep_attributes(_: &fs::Metadata, _: &Path) {}

#[cfg(unix)]
fn link_of(path: &Path, _: &fs::Metadata) -> Result<Kind, String> {
    let target = fs::read_link(path)
        .map_err(|e| format!("„{}“ lässt sich nicht lesen: {e}", path.display()))?;
    Ok(Kind::Link {
        target,
        folder: false,
    })
}

/// Only symbolic links can be made again, not junctions or mounted drives.
#[cfg(windows)]
fn link_of(path: &Path, found: &fs::Metadata) -> Result<Kind, String> {
    use std::os::windows::{ffi::OsStrExt, fs::FileTypeExt};
    use windows_sys::Win32::{
        Foundation::INVALID_HANDLE_VALUE,
        Storage::FileSystem::{FindClose, FindFirstFileW, WIN32_FIND_DATAW},
        System::SystemServices::IO_REPARSE_TAG_SYMLINK,
    };

    let failed = || {
        format!(
            "„{}“ ist eine Verknüpfung, die Archieve nicht verschieben kann.",
            path.display()
        )
    };
    let full = std::path::absolute(path).map_err(|_| failed())?;
    let wide: Vec<u16> = full.as_os_str().encode_wide().chain([0]).collect();
    let mut data = WIN32_FIND_DATAW::default();
    // SAFETY: the path ends in zero, and `data` is there to be written.
    let handle = unsafe { FindFirstFileW(wide.as_ptr(), &mut data) };
    if handle == INVALID_HANDLE_VALUE {
        return Err(failed());
    }
    // SAFETY: the handle was just opened.
    unsafe { FindClose(handle) };
    if data.dwReserved0 != IO_REPARSE_TAG_SYMLINK {
        return Err(failed());
    }
    Ok(Kind::Link {
        target: fs::read_link(path).map_err(|_| failed())?,
        folder: found.file_type().is_symlink_dir(),
    })
}

#[cfg(unix)]
fn link(target: &Path, at: &Path, _folder: bool) -> io::Result<()> {
    std::os::unix::fs::symlink(target, at)
}

#[cfg(windows)]
fn link(target: &Path, at: &Path, folder: bool) -> io::Result<()> {
    match folder {
        true => std::os::windows::fs::symlink_dir(target, at),
        false => std::os::windows::fs::symlink_file(target, at),
    }
}

/// Nothing can be removed from a folder that is protected against writing. Links are not
/// followed. On Windows, `remove` sees to that.
fn allow_writing(folder: &Path) {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let Ok(found) = fs::symlink_metadata(folder) else {
            return;
        };
        if !found.is_dir() {
            return;
        }
        let mode = found.permissions().mode();
        if mode & 0o700 != 0o700 {
            let _ = fs::set_permissions(folder, fs::Permissions::from_mode(mode | 0o700));
        }
        for entry in fs::read_dir(folder).into_iter().flatten().flatten() {
            allow_writing(&entry.path());
        }
    }
    #[cfg(not(unix))]
    let _ = folder;
}

#[cfg(test)]
#[path = "moving_tests.rs"]
mod tests;
