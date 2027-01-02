use std::{collections::BTreeMap, time::Duration};

use super::*;
use crate::{
    games::{
        UPDATE_INTERRUPTED,
        tests::{ID, Setup, entries, paths},
    },
    unpack::tests::zip,
};

const SOLID: &[u8] = include_bytes!("../tests/solid.7z");

type Files<'a> = &'a [(&'a str, &'a [u8])];

/// Bytes that do not compress.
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

/// Makes `version` the newest one.
fn release(setup: &Setup, version: &str, packages: &[&str]) {
    let mut remote = setup.remote.lock().unwrap();
    for release in &mut remote.releases {
        release.2 = false;
    }
    let packages = packages.iter().map(|p| p.to_string()).collect();
    remote.releases.push((version.into(), packages, true));
}

/// A whole version as an unpacked folder or a ZIP.
fn whole(setup: &Setup, version: &str, is_archive: bool, files: Files) {
    let name = if is_archive {
        format!("v{version}.zip")
    } else {
        format!("v{version}")
    };
    if is_archive {
        setup.package(&name, true, &[(&name, &zip(files))]);
    } else {
        setup.package(&name, false, files);
    }
    release(setup, version, &[&name]);
}

/// An incremental package, on top of the packages of `from`.
fn step(setup: &Setup, from: &str, to: &str, is_archive: bool, files: Files) -> String {
    let mut name = format!("v{from}-to-v{to}");
    if is_archive {
        name.push_str(".zip");
        setup.package(&name, true, &[(&name, &zip(files))]);
    } else {
        setup.package(&name, false, files);
    }
    let mut remote = setup.remote.lock().unwrap();
    remote
        .updates
        .insert(name.clone(), (from.into(), to.into()));
    let mut packages = (remote.releases.iter())
        .find(|r| r.0 == from)
        .map_or_else(Vec::new, |r| r.1.clone());
    drop(remote);
    packages.push(name.clone());
    let packages: Vec<&str> = packages.iter().map(String::as_str).collect();
    release(setup, to, &packages);
    name
}

/// A server with one version 1, which is installed.
async fn installed(files: Files<'_>) -> Setup {
    let setup = Setup::new().await;
    whole(&setup, "1", false, files);
    setup.install(ID, "Spiel").await;
    setup.assert_ready(ID);
    setup.asked();
    setup
}

async fn update(setup: &Setup) {
    setup.games.prepare_update(ID, Some("neu".into())).unwrap();
    setup.games.install(&setup.connection, ID).await;
}

fn assert_updated(setup: &Setup, version: &str) {
    let shown = setup.shown(ID).unwrap();
    assert!(
        shown.update.is_none(),
        "{:?}",
        shown.update.and_then(|u| u.error)
    );
    assert_eq!(shown.status, Status::Ready);
    assert_eq!(shown.version.as_deref(), Some(version));
    assert!(!setup.workshop_of_update().exists());
    assert!(!setup.games.game(ID).unwrap().unfinished);
}

fn failure(setup: &Setup) -> (String, bool) {
    let update = setup.shown(ID).unwrap().update.unwrap();
    assert_eq!(update.status, Status::Failed);
    (update.error.unwrap(), update.begun)
}

impl Setup {
    fn game_folder(&self) -> PathBuf {
        self.folder.join("Spiel")
    }

    fn workshop_of_update(&self) -> PathBuf {
        workshop_of(&self.game_folder(), ID).unwrap()
    }

    fn write(&self, path: &str, bytes: &[u8]) {
        let path = self.game_folder().join(path);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, bytes).unwrap();
    }

    /// The update is loaded, but not applied, as the game seems to run.
    async fn loaded_only(&self) {
        self.games.busy.lock().unwrap().running.push(ID.into());
        update(self).await;
        assert_eq!(failure(self), (RUNNING.into(), false));
        self.games.busy.lock().unwrap().running.clear();
    }

    fn paths_asked(&self) -> Vec<String> {
        let mut paths: Vec<_> = self.asked().into_iter().map(|a| a.0).collect();
        paths.sort();
        paths
    }
}

/// Every file in the folder, but those of Archieve.
fn tree(folder: &Path) -> BTreeMap<String, String> {
    let mut files = BTreeMap::new();
    walk(folder, "", &mut |path, kind| {
        if !kind.is_dir() && !path.starts_with(".archieve") {
            let bytes = fs::read(folder.join(path)).unwrap();
            files.insert(
                path.to_owned(),
                String::from_utf8_lossy(&bytes).into_owned(),
            );
        }
    })
    .unwrap();
    files
}

fn expected(files: &[(&str, &str)]) -> BTreeMap<String, String> {
    files
        .iter()
        .map(|(a, b)| (a.to_string(), b.to_string()))
        .collect()
}

#[tokio::test]
async fn a_whole_version_replaces_the_old_one() {
    for is_archive in [false, true] {
        let setup = installed(&[
            ("same.txt", b"bleibt"),
            ("a.txt", b"alt"),
            ("old/gone.txt", b"weg"),
        ])
        .await;
        whole(
            &setup,
            "2",
            is_archive,
            &[
                ("same.txt", b"bleibt"),
                ("a.txt", b"ganz neu"),
                ("new/b.txt", b"dazu"),
            ],
        );
        update(&setup).await;
        assert_updated(&setup, "2");
        assert_eq!(
            tree(&setup.game_folder()),
            expected(&[
                ("a.txt", "ganz neu"),
                ("new/b.txt", "dazu"),
                ("same.txt", "bleibt")
            ])
        );
        assert!(!setup.game_folder().join("old").exists());
        assert_eq!(setup.shown(ID).unwrap().aside, None);
        // The manifest counts the new files as unchanged.
        let manifest = read_manifest(&setup.game_folder());
        assert_eq!(manifest.len(), 3);
        for noted in manifest {
            assert!(is_unchanged(&setup.game_folder().join(&noted.path), &noted));
        }
    }
}

#[tokio::test]
async fn nothing_happens_if_the_newest_is_installed() {
    let setup = installed(&[("a.txt", b"eins")]).await;
    update(&setup).await;
    assert_updated(&setup, "1");
    assert!(setup.asked().is_empty());
}

/// As if an admin had renamed the only version on the server.
fn rename(setup: &Setup, from: &str, to: &str) {
    let mut remote = setup.remote.lock().unwrap();
    remote.releases[0].0 = to.into();
    remote.formerly.insert(to.into(), vec![from.into()]);
}

#[tokio::test]
async fn a_renamed_version_is_no_update() {
    let setup = installed(&[("a.txt", b"eins")]).await;
    rename(&setup, "1", "v1");
    update(&setup).await;
    assert_updated(&setup, "1");
    assert!(setup.asked().is_empty());
}

#[tokio::test]
async fn updates_lead_on_from_the_former_name() {
    let setup = installed(&[("a.txt", b"eins"), ("big.bin", &noise(1, 5000))]).await;
    rename(&setup, "1", "v1");
    step(&setup, "v1", "v2", false, &[("a.txt", b"zwei")]);
    update(&setup).await;
    assert_updated(&setup, "v2");
    assert_eq!(setup.paths_asked(), ["a.txt"]);
}

#[tokio::test]
async fn a_wanted_version_is_found_by_its_former_name() {
    let setup = Setup::new().await;
    whole(&setup, "1", false, &[("a.txt", b"eins")]);
    whole(&setup, "2", false, &[("a.txt", b"zwei")]);
    rename(&setup, "1", "v1");
    setup
        .games
        .prepare(ID, "Spiel", Some("1".into()), None)
        .unwrap();
    setup.games.install(&setup.connection, ID).await;
    assert_eq!(setup.shown(ID).unwrap().version.as_deref(), Some("v1"));
}

#[tokio::test]
async fn a_version_of_the_same_name_comes_before_a_former_name() {
    let setup = installed(&[("a.txt", b"eins")]).await;
    whole(&setup, "2", false, &[("a.txt", b"zwei")]);
    setup
        .remote
        .lock()
        .unwrap()
        .formerly
        .insert("2".into(), vec!["1".into()]);
    update(&setup).await;
    assert_updated(&setup, "2");
}

#[tokio::test]
async fn small_updates_are_chained() {
    let setup = installed(&[("a.txt", b"eins"), ("big.bin", &noise(1, 5000))]).await;
    let first = step(&setup, "1", "2", false, &[("a.txt", b"zwei")]);
    step(&setup, "2", "3", true, &[("c.txt", b"drei")]);
    // The same packages and everything else as a whole version would be more.
    assert_eq!(setup.remote.lock().unwrap().releases[2].1[1], first);
    update(&setup).await;
    assert_updated(&setup, "3");
    let found = tree(&setup.game_folder());
    assert_eq!((&*found["a.txt"], &*found["c.txt"]), ("zwei", "drei"));
    assert!(found.contains_key("big.bin"));
    assert!(!setup.paths_asked().contains(&"big.bin".into()));
}

#[tokio::test]
async fn the_smaller_way_wins() {
    for small_update in [true, false] {
        let setup = installed(&[("a.txt", b"eins")]).await;
        let size = if small_update { 10 } else { 5000 };
        // Version 2 as a whole, and an update that leads to it.
        whole(&setup, "2", false, &[("full.txt", &noise(1, 100))]);
        setup.package("up", false, &[("up.txt", &noise(2, size))]);
        setup
            .remote
            .lock()
            .unwrap()
            .updates
            .insert("up".into(), ("1".into(), "2".into()));
        update(&setup).await;
        assert_updated(&setup, "2");
        let asked = if small_update { "up.txt" } else { "full.txt" };
        assert_eq!(setup.paths_asked(), [asked]);
        // Only a whole version removes what it does not have.
        assert_eq!(setup.game_folder().join("a.txt").exists(), small_update);
    }
}

#[tokio::test]
async fn a_gap_in_the_chain_means_the_whole_version() {
    let setup = installed(&[("a.txt", b"eins")]).await;
    step(&setup, "2", "3", false, &[("c.txt", b"drei")]);
    setup.package("v3", false, &[("full.txt", &noise(1, 5000))]);
    release(&setup, "3", &["v3"]);
    update(&setup).await;
    assert_updated(&setup, "3");
    assert_eq!(setup.paths_asked(), ["full.txt"]);
}

#[tokio::test]
async fn the_order_of_the_server_counts() {
    let setup = installed(&[("a.txt", b"eins")]).await;
    whole(&setup, "0.5", false, &[("a.txt", b"frueher")]);
    update(&setup).await;
    assert_updated(&setup, "0.5");
    assert_eq!(setup.read("Spiel/a.txt"), "frueher");
}

#[tokio::test]
async fn a_deletion_list_removes_what_it_names() {
    for is_archive in [false, true] {
        let setup = installed(&[
            ("data/Gone.txt", b"weg"),
            ("data/stays.txt", b"da"),
            ("sub/only.txt", b"weg"),
            ("again.txt", b"alt"),
        ])
        .await;
        let list = "\u{feff}Data/gone.txt\r\n\r\nsub\\only.txt\nagain.txt\nnirgends.txt\n";
        step(
            &setup,
            "1",
            "2",
            is_archive,
            &[(DELETION_LIST, list.as_bytes()), ("again.txt", b"neu da")],
        );
        update(&setup).await;
        assert_updated(&setup, "2");
        assert_eq!(
            tree(&setup.game_folder()),
            expected(&[("data/stays.txt", "da"), ("again.txt", "neu da")])
        );
        assert!(!setup.game_folder().join("sub").exists());
        assert!(!setup.game_folder().join(DELETION_LIST).exists());
    }
}

#[tokio::test]
async fn a_deletion_list_counts_when_a_chain_is_installed() {
    for is_archive in [false, true] {
        let setup = Setup::new().await;
        whole(
            &setup,
            "1",
            true,
            &[
                ("a.txt", b"eins"),
                ("sub/gone.txt", b"weg"),
                (DELETION_LIST, b"a.txt"),
            ],
        );
        step(
            &setup,
            "1",
            "2",
            is_archive,
            &[(DELETION_LIST, b"sub/GONE.txt"), ("b.txt", b"zwei")],
        );
        step(&setup, "2", "3", false, &[("c.bin", &noise(1, 100_000))]);
        setup.games.prepare(ID, "Spiel", None, None).unwrap();
        setup.games.install(&setup.connection, ID).await;
        setup.assert_ready(ID);
        let found = tree(&setup.game_folder());
        let names: Vec<_> = found.keys().collect();
        assert_eq!(names, ["a.txt", "b.txt", "c.bin"]);
        assert!(!setup.game_folder().join("sub").exists());
        assert!(!setup.game_folder().join(DELETION_LIST).exists());
        let manifest = read_manifest(&setup.game_folder());
        assert_eq!(manifest.len(), 3);
    }
}

#[tokio::test]
async fn going_on_does_not_miss_what_a_list_removed() {
    let mut setup = Setup::new().await;
    whole(&setup, "1", true, &[("a.txt", b"eins"), ("b.txt", b"zwei")]);
    step(&setup, "1", "2", true, &[(DELETION_LIST, b"a.txt")]);
    let (c, d) = (noise(1, 1_200_000), noise(2, 1_200_000));
    step(&setup, "2", "3", true, &[("c.bin", &c), ("d.bin", &d)]);
    // In the middle of the last package.
    {
        let mut remote = setup.remote.lock().unwrap();
        remote.cut = Some(1_800_000);
        remote.then = Some(404);
    }
    setup.install(ID, "Spiel").await;
    setup.error();
    assert!(!setup.workshop().join("game/a.txt").exists());
    assert!(setup.workshop().join("deleted-1.json").exists());
    let progress = fs::read_to_string(setup.workshop().join("progress.json")).unwrap();
    assert!(progress.contains("\"package\":2"), "{progress}");
    setup.remote.lock().unwrap().then = None;
    setup.asked();
    setup.restart();
    setup.install(ID, "Spiel").await;
    setup.assert_ready(ID);
    // Nothing of the first two packages is read from the start again.
    let asked = setup.asked();
    assert!(
        !asked
            .iter()
            .any(|a| a.0 == "v3.zip" || a.0 != "v2-to-v3.zip" && a.1.is_none()),
        "{asked:?}"
    );
    assert_eq!(
        tree(&setup.game_folder()).keys().collect::<Vec<_>>(),
        ["b.txt", "c.bin", "d.bin"]
    );
}

#[tokio::test]
async fn an_invalid_deletion_list_changes_nothing() {
    for list in [
        &b"../x"[..],
        b"/etc/passwd",
        b"a.txt\nC:/x",
        b"sub/",
        b"\xff",
    ] {
        let setup = installed(&[("a.txt", b"eins")]).await;
        step(
            &setup,
            "1",
            "2",
            false,
            &[(DELETION_LIST, list), ("b.txt", b"zwei")],
        );
        update(&setup).await;
        let (error, begun) = failure(&setup);
        assert!(error.contains("Löschliste") && !begun, "{error}");
        assert_eq!(tree(&setup.game_folder()), expected(&[("a.txt", "eins")]));
    }
}

#[tokio::test]
async fn own_files_are_never_lost() {
    let setup = installed(&[
        ("untouched.cfg", b"vorgabe"),
        ("changed.cfg", b"vorgabe"),
        ("listed.cfg", b"vorgabe"),
        ("removed.cfg", b"vorgabe"),
    ])
    .await;
    setup.write("untouched.cfg", b"meine Einstellung");
    setup.write("changed.cfg", b"auch meine Einstellung");
    setup.write("removed.cfg", b"noch eine Einstellung");
    setup.write("saves/slot1", b"Spielstand");
    setup.write("new.dat", b"mein Mod");
    whole(
        &setup,
        "2",
        false,
        &[
            ("untouched.cfg", b"vorgabe"),
            ("changed.cfg", b"neue vorgabe"),
            ("new.dat", b"vom Spiel"),
        ],
    );
    update(&setup).await;
    assert_updated(&setup, "2");
    assert_eq!(
        tree(&setup.game_folder()),
        expected(&[
            ("Gesicherte Dateien/1/changed.cfg", "auch meine Einstellung"),
            ("Gesicherte Dateien/1/new.dat", "mein Mod"),
            ("changed.cfg", "neue vorgabe"),
            ("new.dat", "vom Spiel"),
            ("removed.cfg", "noch eine Einstellung"),
            ("saves/slot1", "Spielstand"),
            ("untouched.cfg", "meine Einstellung"),
        ])
    );
    let aside = setup.shown(ID).unwrap().aside.unwrap();
    assert_eq!(
        Path::new(&aside),
        setup.game_folder().join("Gesicherte Dateien").join("1")
    );

    // It still counts as changed, and the next folder does not take the place of the first.
    setup.write("changed.cfg", b"wieder ganz meine");
    whole(
        &setup,
        "3",
        false,
        &[
            ("untouched.cfg", b"ganz neue vorgabe"),
            ("changed.cfg", b"dritte"),
        ],
    );
    fs::create_dir_all(setup.game_folder().join("Gesicherte Dateien/2")).unwrap();
    update(&setup).await;
    assert_updated(&setup, "3");
    let found = tree(&setup.game_folder());
    assert_eq!(
        found["Gesicherte Dateien/2 (2)/untouched.cfg"],
        "meine Einstellung"
    );
    assert_eq!(
        found["Gesicherte Dateien/2 (2)/changed.cfg"],
        "wieder ganz meine"
    );
    assert_eq!(found["Gesicherte Dateien/1/new.dat"], "mein Mod");
}

#[tokio::test]
async fn a_changed_file_that_a_list_names_stays() {
    let setup = installed(&[("a.cfg", b"vorgabe"), ("b.cfg", b"vorgabe")]).await;
    setup.write("a.cfg", b"meine Einstellung");
    step(&setup, "1", "2", false, &[(DELETION_LIST, b"a.cfg\nb.cfg")]);
    update(&setup).await;
    assert_updated(&setup, "2");
    assert_eq!(
        tree(&setup.game_folder()),
        expected(&[("a.cfg", "meine Einstellung")])
    );
}

#[tokio::test]
async fn without_a_manifest_no_file_counts_as_unchanged() {
    let setup = installed(&[("a.txt", b"eins"), ("b.txt", b"zwei"), ("c.txt", b"drei")]).await;
    fs::remove_file(setup.game_folder().join(MANIFEST)).unwrap();
    whole(&setup, "2", false, &[("a.txt", b"neu"), ("b.txt", b"zwei")]);
    update(&setup).await;
    assert_updated(&setup, "2");
    assert_eq!(
        tree(&setup.game_folder()),
        expected(&[
            ("Gesicherte Dateien/1/a.txt", "eins"),
            ("a.txt", "neu"),
            ("b.txt", "zwei"),
            ("c.txt", "drei"),
        ])
    );
}

#[tokio::test]
async fn names_that_differ_in_case_are_one_file() {
    let setup = installed(&[("Data/data.pak", b"alt")]).await;
    whole(
        &setup,
        "2",
        false,
        &[("data/Data.pak", b"neuer"), ("DATA/more.pak", b"mehr")],
    );
    update(&setup).await;
    assert_updated(&setup, "2");
    assert_eq!(
        tree(&setup.game_folder()),
        expected(&[("Data/data.pak", "neuer"), ("Data/more.pak", "mehr")])
    );
}

#[tokio::test]
async fn files_and_folders_can_take_each_others_place() {
    let setup = installed(&[("a", b"Datei"), ("b/c", b"im Ordner"), ("d/e", b"weg")]).await;
    setup.write("b/mine", b"meins");
    whole(
        &setup,
        "2",
        false,
        &[
            ("a/x", b"jetzt Ordner"),
            ("b", b"jetzt Datei"),
            ("d", b"auch"),
        ],
    );
    update(&setup).await;
    assert_updated(&setup, "2");
    assert_eq!(
        tree(&setup.game_folder()),
        expected(&[
            ("Gesicherte Dateien/1/b/mine", "meins"),
            ("a/x", "jetzt Ordner"),
            ("b", "jetzt Datei"),
            ("d", "auch"),
        ])
    );
}

#[cfg(unix)]
#[tokio::test]
async fn links_are_not_followed() {
    let setup = installed(&[("data/a", b"alt")]).await;
    let elsewhere = setup.folder.join("elsewhere");
    fs::rename(setup.game_folder().join("data"), &elsewhere).unwrap();
    std::os::unix::fs::symlink(&elsewhere, setup.game_folder().join("data")).unwrap();
    whole(&setup, "2", false, &[("data/a", b"ganz neu")]);
    update(&setup).await;
    assert_updated(&setup, "2");
    assert_eq!(setup.read("Spiel/data/a"), "ganz neu");
    assert_eq!(setup.read("elsewhere/a"), "alt");
    let moved = setup.game_folder().join("Gesicherte Dateien/1/data");
    assert!(fs::symlink_metadata(moved).unwrap().is_symlink());
}

/// A game with an update that does a bit of everything.
async fn mixed() -> Setup {
    let setup = installed(&[
        ("a.txt", b"alt"),
        ("same.txt", b"bleibt"),
        ("mine.cfg", b"vorgabe"),
        ("gone/g.txt", b"weg"),
        ("x", b"wird Ordner"),
        ("y/z", b"wird Datei"),
    ])
    .await;
    setup.write("mine.cfg", b"meine Einstellung");
    setup.write("y/own", b"mein Bild");
    setup.write("x", b"mein eigenes x");
    whole(
        &setup,
        "2",
        true,
        &[
            ("a.txt", b"ganz neu"),
            ("same.txt", b"bleibt"),
            ("mine.cfg", b"neue vorgabe"),
            ("new/n.txt", b"dazu"),
            ("x/inside", b"drin"),
            ("y", b"jetzt Datei"),
        ],
    );
    setup
}

fn mixed_result() -> BTreeMap<String, String> {
    expected(&[
        ("Gesicherte Dateien/1/mine.cfg", "meine Einstellung"),
        ("Gesicherte Dateien/1/x", "mein eigenes x"),
        ("Gesicherte Dateien/1/y/own", "mein Bild"),
        ("a.txt", "ganz neu"),
        ("mine.cfg", "neue vorgabe"),
        ("new/n.txt", "dazu"),
        ("same.txt", "bleibt"),
        ("x/inside", "drin"),
        ("y", "jetzt Datei"),
    ])
}

/// How many steps the exchange of `mixed` has, at least.
const MOST_STEPS: usize = 20;

#[tokio::test]
async fn an_update_is_finished_after_a_crash_without_the_server() {
    for count in 0..MOST_STEPS {
        let mut setup = mixed().await;
        Arc::get_mut(&mut setup.games).unwrap().crash_after = Some(count);
        update(&setup).await;
        assert!(failure(&setup).1, "{count}");
        let error = setup.games.start(ID, None).unwrap_err();
        assert!(error.starts_with("Das letzte Update"), "{error}");
        setup.games.cancel(ID);
        assert!(failure(&setup).1);

        setup.restart();
        assert_eq!(failure(&setup), (UPDATE_INTERRUPTED.into(), true));
        setup.games.cancel(ID);
        assert!(setup.workshop_of_update().join(APPLY).exists());
        setup.asked();
        // No server at all.
        let nowhere = Connection::load(setup.folder.join("nowhere.json"));
        setup.games.prepare_update(ID, None).unwrap();
        setup.games.install(&nowhere, ID).await;
        assert_updated(&setup, "2");
        assert_eq!(tree(&setup.game_folder()), mixed_result(), "{count}");
        assert!(setup.asked().is_empty());
    }
}

#[tokio::test]
async fn a_crash_while_completing_loses_nothing() {
    // Every point of the exchange, up to the one before games.json is saved.
    let mut in_completion = 0;
    for count in 0.. {
        let mut setup = mixed().await;
        Arc::get_mut(&mut setup.games).unwrap().crash_after = Some(count);
        update(&setup).await;
        if setup.shown(ID).unwrap().update.is_none() {
            break;
        }
        // The client dies at this point of the next attempt as well, which goes further.
        let workshop = setup.workshop_of_update();
        let completing = !workshop.join("mine/mine.cfg").exists()
            && setup.game_folder().join("Gesicherte Dateien").exists();
        in_completion += usize::from(completing);
        setup.restart();
        let nowhere = Connection::load(setup.folder.join("nowhere.json"));
        setup.games.prepare_update(ID, None).unwrap();
        setup.games.install(&nowhere, ID).await;
        assert_updated(&setup, "2");
        assert_eq!(tree(&setup.game_folder()), mixed_result(), "{count}");
        let aside = fs::read_dir(setup.game_folder().join(ASIDE)).unwrap();
        assert_eq!(aside.count(), 1, "{count}");
    }
    // Between the two files of the user, before the manifest, the marker and games.json.
    assert!(in_completion >= 4, "{in_completion}");
}

#[cfg(unix)]
#[tokio::test]
async fn an_incremental_update_does_not_replace_a_linked_folder() {
    let setup = installed(&[("data/a", b"alt"), ("data/b", b"bleibt")]).await;
    let elsewhere = setup.folder.join("elsewhere");
    fs::rename(setup.game_folder().join("data"), &elsewhere).unwrap();
    std::os::unix::fs::symlink(&elsewhere, setup.game_folder().join("data")).unwrap();
    step(&setup, "1", "2", false, &[("data/a", b"ganz neu")]);
    update(&setup).await;
    assert_eq!(
        failure(&setup),
        (
            "Im Ordner des Spiels ist „data“ eine Verknüpfung. Darin kann Archieve nichts aktualisieren."
                .into(),
            false
        )
    );
    let link = setup.game_folder().join("data");
    assert!(fs::symlink_metadata(link).unwrap().is_symlink());
    assert_eq!(setup.read("Spiel/data/a"), "alt");
    assert_eq!(setup.read("Spiel/data/b"), "bleibt");
    assert!(!setup.game_folder().join(ASIDE).exists());
    assert!(!setup.workshop_of_update().join(APPLY).exists());
}

#[tokio::test]
async fn a_failed_exchange_is_taken_back_after_any_step() {
    let before = tree(&mixed().await.game_folder());
    for count in 0..MOST_STEPS {
        let mut setup = mixed().await;
        Arc::get_mut(&mut setup.games).unwrap().crash_after = Some(count);
        update(&setup).await;
        let workshop = setup.workshop_of_update();
        let bytes = fs::read(workshop.join(APPLY)).unwrap();
        let apply: Apply = serde_json::from_slice(&bytes).unwrap();
        let places = Places::new(&setup.game_folder(), &workshop);
        assert!(steps(&apply, &places).len() < MOST_STEPS);
        // None is left once every file is in its place.
        let Some(staged) = apply
            .place
            .iter()
            .rev()
            .map(|p| workshop.join("game").join(&p.staged))
            .find(|p| p.is_file())
        else {
            continue;
        };
        let bytes = fs::read(&staged).unwrap();
        fs::remove_file(&staged).unwrap();
        setup.restart();
        update(&setup).await;
        let (error, begun) = failure(&setup);
        assert!(error.contains("wie vorher") && !begun, "{count}: {error}");
        assert_eq!(tree(&setup.game_folder()), before, "{count}");
        assert!(!workshop.join(APPLY).exists());
        assert!(!setup.games.game(ID).unwrap().unfinished);
        assert!(!setup.game_folder().join("new").exists());

        // The next attempt loads what is missing.
        fs::write(&staged, bytes).unwrap();
        update(&setup).await;
        assert_updated(&setup, "2");
        assert_eq!(tree(&setup.game_folder()), mixed_result(), "{count}");
    }
}

#[tokio::test]
async fn an_old_file_is_not_taken_for_a_new_one_that_is_gone() {
    let before = tree(&mixed().await.game_folder());
    for name in ["a.txt", "mine.cfg"] {
        let mut setup = mixed().await;
        Arc::get_mut(&mut setup.games).unwrap().crash_after = Some(0);
        update(&setup).await;
        fs::remove_file(setup.workshop_of_update().join("game").join(name)).unwrap();
        setup.restart();
        update(&setup).await;
        let (error, begun) = failure(&setup);
        assert!(error.contains("wie vorher") && !begun, "{error}");
        assert_eq!(tree(&setup.game_folder()), before, "{name}");
    }
}

#[tokio::test]
async fn missing_notes_delete_nothing() {
    let mut setup = mixed().await;
    Arc::get_mut(&mut setup.games).unwrap().crash_after = Some(3);
    update(&setup).await;
    fs::remove_file(setup.workshop_of_update().join(APPLY)).unwrap();
    let before = tree(&setup.workshop_of_update());
    setup.restart();
    update(&setup).await;
    let (error, begun) = failure(&setup);
    assert!(error.contains("nichts gelöscht") && begun, "{error}");
    assert_eq!(tree(&setup.workshop_of_update()), before);

    // Giving the game up takes the update with it.
    setup.games.uninstall(ID).await.unwrap();
    assert!(setup.shown(ID).is_none());
    assert!(!setup.game_folder().exists());
    assert!(!setup.workshop_of_update().exists());
}

#[tokio::test]
async fn a_running_game_is_not_changed() {
    let setup = installed(&[("a.txt", b"alt")]).await;
    whole(&setup, "2", false, &[("a.txt", b"ganz neu")]);
    setup.loaded_only().await;
    assert_eq!(setup.read("Spiel/a.txt"), "alt");
    let shown = setup.shown(ID).unwrap();
    assert_eq!(shown.version.as_deref(), Some("1"));
    assert_eq!(shown.update.unwrap().version.as_deref(), Some("neu"));
    assert_eq!(setup.games.overview().games.len(), 1);
    setup.asked();
    update(&setup).await;
    assert_updated(&setup, "2");
    // It was loaded already.
    assert!(setup.asked().is_empty());
}

#[tokio::test]
async fn a_cancelled_update_goes_on_or_is_given_up() {
    let mut setup = installed(&[("a.txt", b"alt")]).await;
    setup.games.keep_picture(ID, b"bild");
    let large = noise(1, 100_000);
    whole(&setup, "2", false, &[("big.bin", &large)]);
    for give_up in [false, true] {
        {
            let mut remote = setup.remote.lock().unwrap();
            remote.break_at = Some(30_000);
            remote.then = Some(404);
        }
        update(&setup).await;
        let (_, begun) = failure(&setup);
        assert!(!begun);
        assert!(setup.workshop_of_update().exists());
        let error = setup.games.prepare(ID, "Spiel", None, None).unwrap_err();
        assert!(error.contains("schon installiert"), "{error}");
        setup.remote.lock().unwrap().then = None;
        setup.asked();
        if give_up {
            setup.games.cancel(ID);
            assert!(setup.shown(ID).unwrap().update.is_none());
            assert!(!setup.workshop_of_update().exists());
            assert_eq!(setup.read("Spiel/a.txt"), "alt");
            assert!(setup.games.picture(ID).is_some());
        } else {
            setup.restart();
            assert_eq!(failure(&setup).0, UPDATE_INTERRUPTED);
            update(&setup).await;
            assert_updated(&setup, "2");
            assert_eq!(setup.asked()[0].1.as_deref(), Some("bytes=30000-"));
            assert!(fs::read(setup.game_folder().join("big.bin")).unwrap() == large);
            whole(&setup, "3", false, &[("big.bin", &noise(2, 100_000))]);
            fs::write(setup.game_folder().join("a.txt"), "alt").unwrap();
        }
    }
}

#[tokio::test]
async fn cancelling_while_loading_leaves_the_game_alone() {
    let setup = installed(&[("a.txt", b"alt")]).await;
    whole(&setup, "2", false, &[("big.bin", &noise(1, 100_000))]);
    {
        let mut remote = setup.remote.lock().unwrap();
        remote.break_at = Some(30_000);
        remote.then = Some(503);
    }
    setup.games.prepare_update(ID, None).unwrap();
    tokio::join!(setup.games.install(&setup.connection, ID), async {
        while setup.shown(ID).unwrap().update.is_none_or(|u| u.done == 0) {
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
        let error = setup.games.uninstall(ID).await.unwrap_err();
        assert!(error.contains("wird gerade aktualisiert"), "{error}");
        setup.games.cancel(ID);
    });
    assert!(setup.shown(ID).unwrap().update.is_none());
    assert!(!setup.workshop_of_update().exists());
    assert_eq!(tree(&setup.game_folder()), expected(&[("a.txt", "alt")]));
}

#[tokio::test]
async fn a_foreign_folder_is_not_touched() {
    let setup = installed(&[("a.txt", b"alt")]).await;
    whole(&setup, "2", false, &[("a.txt", b"ganz neu")]);
    fs::remove_file(setup.game_folder().join(MARKER)).unwrap();
    update(&setup).await;
    assert!(failure(&setup).0.contains("nichts geändert"));
    assert_eq!(setup.read("Spiel/a.txt"), "alt");
}

#[tokio::test]
async fn unchanged_files_are_not_loaded() {
    let big = noise(1, 100_000);
    let mut setup = installed(&[("big.bin", &big), ("a.txt", b"alt")]).await;
    whole(
        &setup,
        "2",
        false,
        &[("big.bin", &big), ("a.txt", b"ganz neu")],
    );
    // Room for the small file only.
    Arc::get_mut(&mut setup.games).unwrap().free_space = |_| Ok(20_000);
    update(&setup).await;
    assert_updated(&setup, "2");
    assert_eq!(setup.paths_asked(), ["a.txt"]);

    // A ZIP knows checksums, which also tell for a game without a manifest.
    fs::remove_file(setup.game_folder().join(MANIFEST)).unwrap();
    let other = noise(2, 9_000_000);
    setup.write("other.bin", &other);
    whole(
        &setup,
        "3",
        true,
        &[("big.bin", &big), ("other.bin", &other), ("a.txt", b"drei")],
    );
    setup.remote.lock().unwrap().sent = 0;
    update(&setup).await;
    assert_updated(&setup, "3");
    let sent = setup.remote.lock().unwrap().sent;
    assert!(sent < other.len(), "{sent}");
}

#[tokio::test]
async fn seven_zip_does_not_write_unchanged_files() {
    let mut setup = Setup::new().await;
    setup.package("one.7z", true, &[("one.7z", SOLID)]);
    release(&setup, "1", &["one.7z"]);
    setup.install(ID, "Spiel").await;
    setup.assert_ready(ID);
    let clean = tree(&setup.game_folder());
    setup.package("two.7z", true, &[("two.7z", SOLID)]);
    release(&setup, "2", &["two.7z"]);

    // Everything is there, so the block is not even read.
    Arc::get_mut(&mut setup.games).unwrap().free_space = |_| Ok(0);
    setup.asked();
    setup.loaded_only().await;
    let staged = tree(&setup.workshop_of_update().join("game"));
    assert!(staged.is_empty(), "{:?}", staged.keys());
    Arc::get_mut(&mut setup.games).unwrap().free_space = |_| Ok(u64::MAX);

    // Some are missing. The connection breaks, and what was kept is read back from the game.
    for name in ["c/three.bin", "d.txt"] {
        fs::remove_file(setup.game_folder().join(name)).unwrap();
    }
    {
        let mut remote = setup.remote.lock().unwrap();
        remote.cut = Some(13_000);
        remote.then = Some(404);
    }
    update(&setup).await;
    failure(&setup);
    let noted = fs::read_to_string(setup.workshop_of_update().join("progress.json")).unwrap();
    assert!(noted.contains("\"packed\""), "{noted}");
    setup.remote.lock().unwrap().then = None;
    setup.asked();
    setup.loaded_only().await;
    let asked = setup.asked();
    // Only the directory is read from the start.
    let from_start =
        |range: &Option<String>| range.as_deref().is_none_or(|r| r.starts_with("bytes=0-"));
    assert!(
        asked.iter().filter(|a| from_start(&a.1)).count() <= 1,
        "{asked:?}"
    );
    let staged = tree(&setup.workshop_of_update().join("game"));
    assert_eq!(staged.keys().collect::<Vec<_>>(), ["c/three.bin", "d.txt"]);
    update(&setup).await;
    assert_updated(&setup, "2");
    assert!(tree(&setup.game_folder()) == clean);
}

#[tokio::test]
async fn a_kept_file_that_changes_meanwhile_is_loaded_after_all() {
    let big = noise(1, 100_000);
    let setup = installed(&[("big.bin", &big), ("a.txt", b"alt")]).await;
    whole(
        &setup,
        "2",
        false,
        &[("big.bin", &big), ("a.txt", b"ganz neu")],
    );
    setup.loaded_only().await;
    fs::remove_file(setup.game_folder().join("big.bin")).unwrap();
    setup.asked();
    update(&setup).await;
    assert_updated(&setup, "2");
    assert_eq!(setup.paths_asked(), ["a.txt", "big.bin"]);
    assert!(fs::read(setup.game_folder().join("big.bin")).unwrap() == big);
}

#[tokio::test]
async fn games_of_an_older_client_can_be_updated() {
    let mut setup = installed(&[("a.txt", b"alt")]).await;
    let file = setup.games.file.clone();
    let mut saved: serde_json::Value = serde_json::from_slice(&fs::read(&file).unwrap()).unwrap();
    let game = saved["games"][0].as_object_mut().unwrap();
    game.remove("unfinished");
    game.remove("aside");
    fs::write(&file, saved.to_string()).unwrap();
    setup.restart();
    setup.assert_ready(ID);
    whole(&setup, "2", false, &[("a.txt", b"ganz neu")]);
    update(&setup).await;
    assert_updated(&setup, "2");
}

#[tokio::test]
async fn games_in_other_and_removed_folders_are_updated() {
    let setup = Setup::new().await;
    whole(&setup, "1", false, &[("a.txt", b"alt")]);
    let second = setup.folder.with_file_name("second");
    setup.games.choose_folder(second.clone(), None).unwrap();
    setup
        .games
        .prepare(ID, "Spiel", None, Some(second.clone()))
        .unwrap();
    setup.games.install(&setup.connection, ID).await;
    setup.assert_ready(ID);

    for (version, text) in [("2", "ganz neu"), ("3", "noch neuer")] {
        whole(&setup, version, false, &[("a.txt", text.as_bytes())]);
        update(&setup).await;
        let shown = setup.shown(ID).unwrap();
        assert!(shown.update.is_none());
        assert_eq!(shown.version.as_deref(), Some(version));
        assert_eq!(
            fs::read_to_string(second.join("Spiel/a.txt")).unwrap(),
            text
        );
        assert!(!setup.game_folder().exists());
        // The second time, the folder is not listed anymore.
        if version == "2" {
            setup.games.remove_folder(&second).unwrap();
        }
    }
}

#[tokio::test]
async fn an_update_keeps_the_choice_and_takes_the_new_entries() {
    let setup = Setup::new().await;
    whole(&setup, "1", false, &[("a.exe", b"1"), ("b.exe", b"1")]);
    setup.remote.lock().unwrap().start_entries = entries(&[("a.exe", None), ("b.exe", None)]);
    setup.install(ID, "Spiel").await;
    setup.games.choose_program(ID, "b.exe").unwrap();

    let files: Files = &[("a.exe", b"2"), ("b.exe", b"2"), ("c.exe", b"2")];
    whole(&setup, "2", false, files);
    setup.remote.lock().unwrap().start_entries = entries(&[("c.exe", Some("-x")), ("d.exe", None)]);
    update(&setup).await;
    assert_updated(&setup, "2");
    let shown = setup.shown(ID).unwrap();
    assert_eq!(paths(&shown), ["c.exe"]);
    assert_eq!(shown.program.as_deref(), Some("b.exe"));
    assert!(setup.games.game(ID).unwrap().by_hand);

    // A page that cannot be read loses nothing.
    whole(&setup, "3", false, &[("a.exe", b"3"), ("c.exe", b"3")]);
    setup.remote.lock().unwrap().no_page = true;
    update(&setup).await;
    assert_updated(&setup, "3");
    let shown = setup.shown(ID).unwrap();
    assert_eq!(paths(&shown), ["c.exe"]);
    assert_eq!(shown.entries[0].arguments.as_deref(), Some("-x"));
    // The chosen file is gone, so the default of the server counts again.
    assert_eq!(shown.program.as_deref(), Some("c.exe"));
    assert!(!setup.games.game(ID).unwrap().by_hand);
}

#[test]
fn deletion_lists_are_read_strictly() {
    let parsed = parse_deletions(b"\xef\xbb\xbfA/b.txt\r\n\n  \nc\\D\n./e").unwrap();
    assert_eq!(parsed, ["a/b.txt", "c/d", "e"]);
    for wrong in ["..", "a/../b", "/a", "a/", "a\\", "x:y", "nul", "a//b"] {
        assert_eq!(parse_deletions(wrong.as_bytes()), None, "{wrong}");
    }
}
