use std::{
    collections::BTreeMap,
    sync::{Mutex, atomic::AtomicUsize},
    time::{Duration, UNIX_EPOCH},
};

use super::*;
use crate::{
    downloads::Downloads,
    games::{
        Status, UPDATE_INTERRUPTED,
        tests::{ID, Setup},
    },
};

const OTHER: &str = "b2";

type Tree = BTreeMap<String, String>;

/// Everything in the folder, with what a move has to keep.
fn tree(folder: &Path) -> Tree {
    let items = scan(folder).unwrap();
    items
        .iter()
        .map(|item| {
            let path = folder.join(&item.path);
            let found = fs::symlink_metadata(&path).unwrap();
            let what = match &item.kind {
                Kind::Folder => format!("folder {}", mode(&found)),
                Kind::File { modified, .. } => {
                    let since = modified.unwrap().duration_since(UNIX_EPOCH).unwrap();
                    let bytes = fs::read(&path).unwrap();
                    let sum = crc32fast::hash(&bytes);
                    format!("file {} {sum} {since:?} {}", bytes.len(), mode(&found))
                }
                Kind::Link { target, .. } => format!("link {}", target.display()),
            };
            (item.path.to_string_lossy().into_owned(), what)
        })
        .collect()
}

#[cfg(unix)]
fn mode(found: &fs::Metadata) -> u32 {
    std::os::unix::fs::PermissionsExt::mode(&found.permissions())
}

#[cfg(not(unix))]
fn mode(found: &fs::Metadata) -> u32 {
    found.permissions().readonly().into()
}

/// A game that is installed in the first of two games folders.
async fn installed() -> (Setup, PathBuf) {
    let setup = Setup::new().await;
    setup.package(
        "v1",
        false,
        &[
            ("Start.sh", b"#!/bin/sh"),
            ("data/maps/a.map", b"eins"),
            ("data/big.bin", &[7; 3 << 20]),
            ("leer.txt", b""),
        ],
    );
    setup.install(ID, "Spiel").await;
    setup.assert_ready(ID);
    setup.asked();
    let game = setup.folder.join("Spiel");
    fs::create_dir_all(game.join("saves/empty")).unwrap();
    #[cfg(unix)]
    {
        use std::os::unix::fs::{PermissionsExt, symlink};
        let only = |path: &str, mode| {
            fs::set_permissions(game.join(path), fs::Permissions::from_mode(mode)).unwrap()
        };
        only("Start.sh", 0o755);
        only("data/maps/a.map", 0o444);
        symlink("data/maps", game.join("maps")).unwrap();
        symlink("/nirgends", game.join("kaputt")).unwrap();
    }
    let old = UNIX_EPOCH + Duration::from_millis(1_000_000_123);
    let file = File::options()
        .write(true)
        .open(game.join("leer.txt"))
        .unwrap();
    file.set_modified(old).unwrap();
    let other = setup.root.join("other");
    setup.games.choose_folder(other.clone(), None).unwrap();
    (setup, other)
}

fn games(setup: &mut Setup) -> &mut Games {
    Arc::get_mut(&mut setup.games).expect("not shared")
}

fn move_to(setup: &Setup, folder: &Path) {
    setup.games.prepare_move(ID, folder).unwrap();
    setup.games.run_moves();
}

fn move_error(setup: &Setup) -> String {
    let moving = setup.shown(ID).unwrap().moving.expect("no move");
    assert_eq!(moving.status, MoveStatus::Failed);
    moving.error.unwrap()
}

/// The folders in a games folder that hold the marker of the game, the workshop included.
fn copies(folder: &Path) -> Vec<PathBuf> {
    let mut found = Vec::new();
    let entries = fs::read_dir(folder).into_iter().flatten().flatten();
    for entry in entries {
        let path = entry.path();
        if owner(&path).as_deref() == Some(ID) {
            found.push(path);
        } else if entry.file_type().unwrap().is_dir() {
            found.extend(copies(&path));
        }
    }
    found
}

/// The game is whole at the noted place, there is no other copy, and nothing is left noted.
fn assert_at(setup: &Setup, folder: &Path, before: &Tree) {
    let game = setup.games.game(ID).unwrap();
    assert_eq!(game.folder, folder.join("Spiel"));
    assert_eq!(&tree(&game.folder), before);
    let shown = setup.shown(ID).unwrap();
    assert!(shown.moving.is_none());
    assert_eq!(
        (shown.status, shown.folder.as_path()),
        (Status::Ready, folder)
    );
    let mut all = copies(&setup.folder);
    all.extend(copies(&setup.root.join("other")));
    assert_eq!(all, std::slice::from_ref(&game.folder));
    let saved = setup.games.current();
    assert!(saved.leftovers.is_empty() && saved.renaming.is_empty());
    assert!(saved.games.len() == 1);
}

#[tokio::test]
async fn a_game_is_copied_with_all_it_has_and_can_move_back() {
    let (setup, other) = installed().await;
    let before = tree(&setup.folder.join("Spiel"));
    setup.games.prepare_move(ID, &other).unwrap();
    let moving = setup.shown(ID).unwrap().moving.unwrap();
    assert_eq!(moving.status, MoveStatus::Waiting);
    assert_eq!(moving.to, other);
    assert_eq!(setup.shown(ID).unwrap().folder, setup.folder);
    assert!(setup.games.occupied().unwrap().contains("verschoben"));
    assert_eq!(setup.games.prepare_move(ID, &other).unwrap_err(), ALREADY);
    setup.games.run_moves();
    assert_at(&setup, &other, &before);
    assert!(setup.games.occupied().is_none());

    assert_eq!(setup.games.prepare_move(ID, &other).unwrap_err(), THERE);
    move_to(&setup, &setup.folder);
    assert_at(&setup, &setup.folder, &before);
}

#[tokio::test]
async fn a_game_on_the_same_drive_is_renamed() {
    let (mut setup, other) = installed().await;
    let before = tree(&setup.folder.join("Spiel"));
    games(&mut setup).same_drive = |_, _| true;
    // A copy would fail.
    games(&mut setup).free_space = |_| Ok(0);
    move_to(&setup, &other);
    assert_at(&setup, &other, &before);
}

#[tokio::test]
async fn it_is_copied_if_the_rename_crosses_devices() {
    let (mut setup, other) = installed().await;
    let before = tree(&setup.folder.join("Spiel"));
    games(&mut setup).same_drive = |_, _| true;
    games(&mut setup).rename_folder = |_, _| Err(io::ErrorKind::CrossesDevices.into());
    move_to(&setup, &other);
    assert_at(&setup, &other, &before);
}

#[tokio::test]
async fn an_update_after_a_move_only_loads_what_changed() {
    let (setup, other) = installed().await;
    move_to(&setup, &other);
    // The times may be rounded by the drive.
    let map = other.join("Spiel/data/big.bin");
    let modified = fs::metadata(&map).unwrap().modified().unwrap();
    let file = File::options().write(true).open(&map).unwrap();
    file.set_modified(modified - Duration::from_millis(1900))
        .unwrap();
    {
        let mut remote = setup.remote.lock().unwrap();
        remote.packages.clear();
    }
    setup.package(
        "v2",
        false,
        &[
            ("Start.sh", b"#!/bin/sh"),
            ("data/maps/a.map", b"eins"),
            ("data/big.bin", &[7; 3 << 20]),
            ("leer.txt", b""),
            ("neu.txt", b"dazu"),
        ],
    );
    setup.remote.lock().unwrap().releases = vec![("2".into(), vec!["v2".into()], true)];
    setup.games.prepare_update(ID, None).unwrap();
    setup.games.install(&setup.connection, ID).await;
    let shown = setup.shown(ID).unwrap();
    assert!(shown.update.is_none());
    assert_eq!(shown.version.as_deref(), Some("2"));
    assert!(shown.aside.is_none());
    let asked: Vec<_> = setup.asked().into_iter().map(|a| a.0).collect();
    assert_eq!(asked, ["neu.txt"]);
    assert_eq!(fs::read(other.join("Spiel/neu.txt")).unwrap(), b"dazu");
}

#[tokio::test]
async fn saved_files_of_the_user_stay_noted() {
    let (setup, other) = installed().await;
    let aside = setup.folder.join("Spiel").join("saves");
    setup
        .games
        .change(|saved| saved.games[0].aside = Some(aside.to_string_lossy().into_owned()))
        .unwrap();
    move_to(&setup, &other);
    let aside = other.join("Spiel").join("saves");
    assert_eq!(
        setup.shown(ID).unwrap().aside.unwrap(),
        aside.to_string_lossy()
    );
}

#[tokio::test]
async fn cancelling_keeps_the_original() {
    let (mut setup, other) = installed().await;
    let before = tree(&setup.folder.join("Spiel"));
    // Waiting.
    setup.games.prepare_move(ID, &other).unwrap();
    setup.games.cancel_move(ID);
    assert!(setup.shown(ID).unwrap().moving.is_none());
    setup.games.run_moves();
    assert_at(&setup, &setup.folder, &before);

    // While copying.
    games(&mut setup).meanwhile = Some(Box::new(|games, _| {
        let busy = games.occupied().unwrap();
        assert!(busy.contains("verschoben"), "{busy}");
        games.cancel_move(ID);
    }));
    move_to(&setup, &other);
    assert_at(&setup, &setup.folder, &before);
    assert!(!other.join(WORKSHOP).join(format!("{ID}-moving")).exists());
}

#[tokio::test]
async fn a_failed_move_leaves_the_original_and_no_copy() {
    let (mut setup, other) = installed().await;
    let game = setup.folder.join("Spiel");
    let before = tree(&game);

    games(&mut setup).free_space = |_| Ok(1000);
    move_to(&setup, &other);
    assert!(move_error(&setup).starts_with("Auf dem Laufwerk fehlen noch 10"));
    setup.games.cancel_move(ID);
    assert_at(&setup, &setup.folder, &before);
    games(&mut setup).free_space = |folder| fs4::available_space(folder);

    // A file changes, and one appears.
    for name in ["leer.txt", "spielstand"] {
        let changed = game.join(name);
        let once = AtomicUsize::new(0);
        games(&mut setup).meanwhile = Some(Box::new(move |_, _| {
            if once.fetch_add(1, Ordering::Relaxed) == 5 {
                fs::write(&changed, "anders").unwrap();
            }
        }));
        move_to(&setup, &other);
        assert!(move_error(&setup).contains("geändert"), "{name}");
        assert!(copies(&other).is_empty());
        assert!(setup.games.current().leftovers.is_empty());
        assert_eq!(setup.games.game(ID).unwrap().folder, game);
    }

    #[cfg(unix)]
    {
        games(&mut setup).meanwhile = None;
        let socket = std::os::unix::net::UnixListener::bind(game.join("s")).unwrap();
        move_to(&setup, &other);
        assert!(move_error(&setup).contains("keine normale Datei"));
        assert!(copies(&other).is_empty());
        drop(socket);
    }
}

#[tokio::test]
async fn what_cannot_be_moved_is_refused() {
    let (mut setup, other) = installed().await;
    let refused = |setup: &Setup, folder: &Path| {
        let error = setup.games.prepare_move(ID, folder).unwrap_err();
        assert!(setup.shown(ID).is_none_or(|g| g.moving.is_none()));
        error
    };
    assert_eq!(refused(&setup, &setup.root.join("fremd")), NOT_LISTED);
    assert!(setup.games.prepare_move(OTHER, &other).is_err());

    setup.games.busy.lock().unwrap().running.push(ID.into());
    assert_eq!(refused(&setup, &other), RUNNING);
    setup.games.busy.lock().unwrap().running.clear();

    // An update that waits, one that failed, and one that is half done.
    setup.games.prepare_update(ID, None).unwrap();
    assert_eq!(refused(&setup, &other), UPDATE_FIRST);
    setup.games.failed(ID, UPDATE_INTERRUPTED.into());
    assert_eq!(refused(&setup, &other), UPDATE_FIRST);
    setup.games.cancel(ID);
    setup
        .games
        .change(|saved| saved.games[0].unfinished = true)
        .unwrap();
    assert_eq!(refused(&setup, &other), UPDATE_FIRST);
    setup
        .games
        .change(|saved| saved.games[0].unfinished = false)
        .unwrap();

    // Another game's folder, as far as the marker says.
    let marker = setup.folder.join("Spiel").join(MARKER);
    fs::write(&marker, r#"{"id":"b2"}"#).unwrap();
    assert!(refused(&setup, &other).contains("nicht der, den Archieve"));
    fs::write(&marker, r#"{"id":"a1"}"#).unwrap();

    // Things that change while the move waits.
    setup.games.prepare_move(ID, &other).unwrap();
    setup.games.busy.lock().unwrap().running.push(ID.into());
    setup.games.run_moves();
    assert_eq!(move_error(&setup), RUNNING);
    setup.games.busy.lock().unwrap().running.clear();

    setup.games.prepare_move(ID, &other).unwrap();
    setup.games.prepare_update(ID, None).unwrap();
    setup.games.run_moves();
    assert_eq!(move_error(&setup), UPDATE_FIRST);
    setup.games.failed(ID, UPDATE_INTERRUPTED.into());
    setup.games.cancel(ID);

    setup.games.prepare_move(ID, &other).unwrap();
    setup.games.remove_folder(&other).unwrap();
    setup.games.run_moves();
    assert_eq!(move_error(&setup), NOT_LISTED);
    setup.games.choose_folder(other.clone(), None).unwrap();

    // Removed from the list while copying.
    let gone = other.clone();
    games(&mut setup).meanwhile = Some(Box::new(move |games, path| {
        if path.ends_with("leer.txt") {
            games.remove_folder(&gone).unwrap();
            assert_eq!(
                games.prepare_update(ID, None).unwrap_err(),
                "Dieses Spiel wird gerade verschoben."
            );
        }
    }));
    move_to(&setup, &other);
    assert_eq!(move_error(&setup), NOT_LISTED);
    assert!(copies(&other).is_empty());
    assert_eq!(copies(&setup.folder), [setup.folder.join("Spiel")]);
}

#[tokio::test]
async fn nothing_interferes_with_a_running_move() {
    let (mut setup, other) = installed().await;
    games(&mut setup).meanwhile = Some(Box::new(|games, _| {
        assert_eq!(
            games.begin_removal(ID).err().unwrap(),
            "Das Spiel wird gerade verschoben. Brich das zuerst ab."
        );
        assert!(games.prepare_update(ID, None).is_err());
        assert!(games.prepare(ID, "Spiel", None, None).is_err());
        assert_eq!(
            games.prepare_move(ID, Path::new("/x")).unwrap_err(),
            NOT_LISTED
        );
        assert!(games.is_moving(ID));
    }));
    setup.games.choose_program(ID, "Start.sh").ok();
    let before = tree(&setup.folder.join("Spiel"));
    move_to(&setup, &other);
    assert_at(&setup, &other, &before);
}

#[tokio::test]
async fn uninstalling_cancels_a_queued_move() {
    let (setup, other) = installed().await;
    setup.games.prepare_move(ID, &other).unwrap();
    setup.games.uninstall(ID).await.unwrap();
    setup.games.run_moves();
    assert!(setup.shown(ID).is_none());
    assert!(copies(&setup.folder).is_empty() && copies(&other).is_empty());
}

#[tokio::test]
async fn a_taken_name_is_left_alone() {
    let (setup, other) = installed().await;
    fs::create_dir(other.join("Spiel")).unwrap();
    fs::write(other.join("Spiel/mein.txt"), "meins").unwrap();
    let before = tree(&setup.folder.join("Spiel"));
    move_to(&setup, &other);
    let game = setup.games.game(ID).unwrap();
    assert_eq!(game.folder, other.join("Spiel (2)"));
    assert_eq!(tree(&game.folder), before);
    assert_eq!(fs::read(other.join("Spiel/mein.txt")).unwrap(), b"meins");
}

#[tokio::test]
async fn two_games_move_in_the_order_asked() {
    let (mut setup, other) = installed().await;
    setup.install(OTHER, "Zweites").await;
    let seen = Arc::new(Mutex::new(Vec::new()));
    let log = seen.clone();
    games(&mut setup).meanwhile = Some(Box::new(move |games, _| {
        let moves = games.moves.lock().unwrap();
        let running = moves.iter().find(|m| m.status == MoveStatus::Moving);
        let id = running.unwrap().id.clone();
        let mut log = log.lock().unwrap();
        if log.last() != Some(&id) {
            log.push(id);
        }
    }));
    setup.games.prepare_move(OTHER, &other).unwrap();
    setup.games.prepare_move(ID, &other).unwrap();
    setup.games.run_moves();
    assert_eq!(*seen.lock().unwrap(), [OTHER, ID]);
    assert_eq!(setup.games.game(ID).unwrap().folder, other.join("Spiel"));
    assert_eq!(
        setup.games.game(OTHER).unwrap().folder,
        other.join("Zweites")
    );
}

/// Dies at the given point of the move. False if the move got through.
fn die(setup: &mut Setup, folder: &Path, count: usize) -> bool {
    games(setup).crash_after = Some(count);
    move_to(setup, folder);
    let died = setup.games.crash_after.is_some()
        && setup
            .games
            .moves
            .lock()
            .unwrap()
            .iter()
            .any(|m| m.status == MoveStatus::Moving);
    let noted = !setup.games.current().leftovers.is_empty();
    died || noted
}

#[tokio::test]
async fn a_crash_at_any_point_of_a_copy_leaves_one_whole_game() {
    let mut points = 0;
    for count in 0.. {
        let (mut setup, other) = installed().await;
        let before = tree(&setup.folder.join("Spiel"));
        let from = setup.folder.clone();
        let died = die(&mut setup, &other, count);
        setup.restart();
        games(&mut setup).same_drive = |_, _| false;
        // Playable at the noted place, even before anything is cleaned up.
        let game = setup.games.game(ID).unwrap();
        assert_eq!(tree(&game.folder), before, "{count}");
        setup.games.clear_leftovers(None);
        let now = game.folder.parent().unwrap().to_path_buf();
        assert!(now == from || now == other);
        assert_at(&setup, &now, &before);
        if !died && now == other {
            break;
        }
        points += 1;
    }
    // The two links of the game are only there on Unix.
    let links = if cfg!(unix) { 2 } else { 0 };
    assert!(points >= 18 + links, "{points}");
}

#[tokio::test]
async fn a_crash_at_any_point_of_a_rename_leaves_the_game() {
    for count in 0..4 {
        let (mut setup, other) = installed().await;
        let before = tree(&setup.folder.join("Spiel"));
        games(&mut setup).same_drive = |_, _| true;
        games(&mut setup).crash_after = Some(count);
        move_to(&setup, &other);
        setup.restart();
        setup.games.clear_leftovers(None);
        // Renamed after the second point.
        let now = if count < 2 { &setup.folder } else { &other };
        assert_at(&setup, now, &before);
    }
}

#[tokio::test]
async fn a_renaming_on_a_missing_drive_stays_noted() {
    let (mut setup, other) = installed().await;
    let before = tree(&setup.folder.join("Spiel"));
    games(&mut setup).same_drive = |_, _| true;
    games(&mut setup).crash_after = Some(2);
    move_to(&setup, &other);
    let away = setup.root.join("away");
    fs::rename(&other, &away).unwrap();
    setup.restart();
    setup.games.clear_leftovers(None);
    assert_eq!(setup.games.current().renaming.len(), 1);
    // The drive comes back.
    fs::rename(&away, &other).unwrap();
    setup.games.clear_leftovers(None);
    assert_at(&setup, &other, &before);
}

/// Moved, but the client died before the original was removed.
async fn not_yet_removed() -> (Setup, PathBuf, Tree) {
    let (mut setup, other) = installed().await;
    let before = tree(&setup.folder.join("Spiel"));
    let (mut count, original) = (0, setup.folder.join("Spiel"));
    loop {
        games(&mut setup).crash_after = Some(count);
        move_to(&setup, &other);
        let saved = setup.games.current();
        if saved.games[0].folder == other.join("Spiel") {
            assert!(original.is_dir());
            break;
        }
        setup.restart();
        setup.games.clear_leftovers(None);
        count += 1;
    }
    setup.restart();
    (setup, other, before)
}

#[tokio::test]
async fn an_original_on_a_missing_drive_is_removed_later() {
    let (setup, other, before) = not_yet_removed().await;
    let away = setup.root.join("away");
    fs::rename(&setup.folder, &away).unwrap();
    setup.games.clear_leftovers(None);
    assert_eq!(setup.games.current().leftovers.len(), 1);
    // An empty mount point.
    fs::create_dir(&setup.folder).unwrap();
    setup.games.clear_leftovers(None);
    assert_eq!(setup.games.current().leftovers.len(), 1);
    fs::remove_dir(&setup.folder).unwrap();
    fs::rename(&away, &setup.folder).unwrap();
    setup.games.clear_leftovers(None);
    assert_at(&setup, &other, &before);
}

#[tokio::test]
async fn an_original_that_cannot_be_deleted_is_tried_again() {
    let (setup, other, before) = not_yet_removed().await;
    // Something is in the way of deleting.
    let blocker = setup.folder.join(WORKSHOP).join(format!("{ID}-removed"));
    fs::write(&blocker, "x").unwrap();
    setup.games.clear_leftovers(None);
    assert_eq!(setup.games.current().leftovers.len(), 1);
    assert_eq!(tree(&setup.folder.join("Spiel")), before);
    // Moving back does not take the old place.
    move_to(&setup, &setup.folder);
    let game = setup.games.game(ID).unwrap();
    assert_eq!(game.folder, setup.folder.join("Spiel (2)"));
    assert_eq!(tree(&game.folder), before);
    assert_eq!(setup.games.current().leftovers.len(), 1);
    assert!(copies(&other).is_empty());

    fs::remove_file(&blocker).unwrap();
    setup.games.clear_leftovers(None);
    assert!(setup.games.current().leftovers.is_empty());
    assert_eq!(copies(&setup.folder), [game.folder]);
}

#[tokio::test]
async fn a_half_removed_original_is_finished() {
    let (setup, other, before) = not_yet_removed().await;
    let removed = setup.folder.join(WORKSHOP).join(format!("{ID}-removed"));
    fs::rename(setup.folder.join("Spiel"), &removed).unwrap();
    fs::remove_file(removed.join(MARKER)).unwrap();
    setup.games.clear_leftovers(None);
    assert!(!removed.exists());
    assert_at(&setup, &other, &before);
}

#[tokio::test]
async fn a_note_never_removes_a_game_or_what_is_not_ours() {
    let (setup, other) = installed().await;
    let before = tree(&setup.folder.join("Spiel"));
    let foreign = other.join("Spiel");
    fs::create_dir(&foreign).unwrap();
    fs::write(foreign.join(MARKER), r#"{"id":"b2"}"#).unwrap();
    for path in [setup.folder.join("Spiel"), foreign.clone(), other.clone()] {
        setup
            .games
            .note_leftover(&Leftover {
                id: ID.into(),
                path,
            })
            .unwrap();
    }
    setup.games.clear_leftovers(None);
    assert_eq!(tree(&setup.folder.join("Spiel")), before);
    assert!(foreign.join(MARKER).is_file());
}

#[tokio::test]
async fn an_old_games_file_still_loads_and_new_fields_are_ignored() {
    let (setup, _) = installed().await;
    let file = setup.root.join("data/games.json");
    let mut json: serde_json::Value = serde_json::from_slice(&fs::read(&file).unwrap()).unwrap();
    let object = json.as_object_mut().unwrap();
    object.remove("renaming");
    object.remove("leftovers");
    // As an older client sees what it does not know.
    object.insert("later".into(), serde_json::json!([{ "id": ID }]));
    fs::write(&file, json.to_string()).unwrap();
    let data = setup.root.join("data");
    let games = Games::load(&data, Arc::new(Downloads::load(&data)), || {});
    assert_eq!(games.installed(), [ID]);
}
