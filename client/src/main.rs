// No console window next to the app on Windows.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod awake;
mod connection;
mod downloads;
mod drives;
mod games;
mod lzma;
mod orders;
mod programs;
mod remote;
mod renewal;
mod shell;
mod shortcuts;
mod unpack;

use std::{
    path::{Path, PathBuf},
    sync::Arc,
};

use connection::{Answer, Connection};
use downloads::{Downloads, Settings};
use drives::{Drive, DriveSpace};
use games::{Choice, Games, Overview};
use orders::{Host as _, Orders};
use renewal::Renewal;
use serde::Serialize;
use shortcuts::{Places, Shortcuts};
use tauri::{
    AppHandle, Emitter, Manager, State, UriSchemeContext, UriSchemeResponder, Wry,
    http::{Request, Response, StatusCode, header},
    ipc,
};
use tauri_plugin_dialog::DialogExt;
use tokio::sync::Notify;

/// The address of the server, or null if none was chosen yet.
#[tauri::command]
fn server(connection: State<'_, Arc<Connection>>) -> Option<String> {
    connection.server()
}

#[tauri::command]
async fn connect(address: String, connection: State<'_, Arc<Connection>>) -> Result<(), String> {
    connection.connect(&address).await
}

#[tauri::command]
async fn disconnect(
    connection: State<'_, Arc<Connection>>,
    orders: State<'_, Arc<Orders>>,
) -> Result<(), String> {
    // The consent to orders was for this server, which is told while there is still a session.
    orders.switch_off().await;
    connection.disconnect()
}

/// Null if the server cannot be reached.
#[tauri::command]
async fn request(
    method: String,
    path: String,
    body: Option<serde_json::Value>,
    connection: State<'_, Arc<Connection>>,
) -> Result<Option<Answer>, String> {
    Ok(connection.request(&method, &path, body).await)
}

/// The bytes of a file from `begin` up to, but not including, `end`.
#[tauri::command]
async fn part(
    path: String,
    begin: u64,
    end: u64,
    connection: State<'_, Arc<Connection>>,
) -> Result<ipc::Response, String> {
    let part = connection.part(&path, begin, end).await;
    part.map(ipc::Response::new).ok_or("no answer".into())
}

/// Saves a file in the user's folder for downloads, and returns where.
#[tauri::command]
async fn download(
    path: String,
    name: String,
    app: AppHandle,
    connection: State<'_, Arc<Connection>>,
    renewal: State<'_, Arc<Renewal>>,
    downloads: State<'_, Arc<Downloads>>,
) -> Result<String, String> {
    // No update of the client cuts it off.
    let _downloading = renewal.downloading();
    let folder = app
        .path()
        .download_dir()
        .map_err(|_| "Dein Ordner für Downloads wurde nicht gefunden.")?;
    let file = connection
        .download(&path, &folder, &name, &downloads)
        .await?;
    Ok(file.display().to_string())
}

/// The speed limit, and whether downloads wait while a game runs.
#[tauri::command]
fn downloads(downloads: State<'_, Arc<Downloads>>) -> Settings {
    downloads.settings()
}

#[tauri::command]
async fn set_downloads(
    settings: Settings,
    app: AppHandle,
    downloads: State<'_, Arc<Downloads>>,
) -> Result<(), String> {
    downloads.set(settings)?;
    // Whether downloads are paused may have changed.
    let _ = app.emit("games", ());
    Ok(())
}

/// What is installed on this computer, and what is on its way.
#[tauri::command]
fn games(games: State<'_, Arc<Games>>) -> Overview {
    games.overview()
}

/// Runs what touches many files away from the window's thread.
async fn background<T: Send + 'static>(
    games: &Arc<Games>,
    work: impl FnOnce(Arc<Games>) -> T + Send + 'static,
) -> Result<T, String> {
    let games = games.clone();
    tauri::async_runtime::spawn_blocking(move || work(games))
        .await
        .map_err(|_| "Das hat nicht geklappt. Bitte versuche es noch einmal.".into())
}

/// The drives that have no games folder yet.
#[tauri::command]
async fn free_drives(games: State<'_, Arc<Games>>) -> Result<Vec<Drive>, String> {
    background(&games, |games| games.free_drives()).await
}

#[tauri::command]
async fn add_games_folder(
    folder: PathBuf,
    app: AppHandle,
    games: State<'_, Arc<Games>>,
) -> Result<(), String> {
    background(&games, move |games| games.choose_folder(folder, None)).await??;
    let _ = app.emit("games", ());
    Ok(())
}

/// Shows the dialog for a folder at `start`, or what is there above it. Returns null if the user
/// changed their mind, and refuses a folder on another drive.
async fn ask_folder(app: &AppHandle, start: PathBuf) -> Result<Option<PathBuf>, String> {
    const FAILED: &str = "Das hat nicht geklappt. Bitte versuche es noch einmal.";
    // A network drive may take long to look at.
    let (start, existing) = tauri::async_runtime::spawn_blocking(move || {
        let existing = start.ancestors().find(|p| p.is_dir()).map(PathBuf::from);
        (start, existing)
    })
    .await
    .map_err(|_| FAILED)?;
    let mut dialog = app
        .dialog()
        .file()
        .set_title("Ordner für deine Spiele wählen");
    if let Some(existing) = existing {
        dialog = dialog.set_directory(existing);
    }
    let (sender, receiver) = tokio::sync::oneshot::channel();
    dialog.pick_folder(move |folder| {
        let _ = sender.send(folder);
    });
    let Some(folder) = receiver.await.ok().flatten() else {
        return Ok(None);
    };
    let folder = folder
        .into_path()
        .map_err(|_| "Dieser Ordner lässt sich nicht verwenden.")?;
    let (same, folder) =
        tauri::async_runtime::spawn_blocking(move || (drives::same(&start, &folder), folder))
            .await
            .map_err(|_| FAILED)?;
    if !same {
        return Err(
            "Dieser Ordner liegt auf einem anderen Laufwerk. Wähle einen auf demselben Laufwerk."
                .into(),
        );
    }
    Ok(Some(folder))
}

/// Only asks for a folder on the drive of `start`, nothing is saved.
#[tauri::command]
async fn pick_folder(start: PathBuf, app: AppHandle) -> Result<Option<PathBuf>, String> {
    ask_folder(&app, start).await
}

/// Lets the user put another folder of the same drive in the place of a games folder.
/// Returns null if they changed their mind.
#[tauri::command]
async fn change_games_folder(
    folder: PathBuf,
    app: AppHandle,
    games: State<'_, Arc<Games>>,
) -> Result<Option<PathBuf>, String> {
    let Some(chosen) = ask_folder(&app, folder.clone()).await? else {
        return Ok(None);
    };
    let new = chosen.clone();
    background(&games, move |games| games.choose_folder(new, Some(&folder))).await??;
    let _ = app.emit("games", ());
    Ok(Some(chosen))
}

#[tauri::command]
async fn set_default_folder(
    folder: PathBuf,
    app: AppHandle,
    games: State<'_, Arc<Games>>,
) -> Result<(), String> {
    background(&games, move |games| games.set_default_folder(&folder)).await??;
    let _ = app.emit("games", ());
    Ok(())
}

/// Only forgets the folder, nothing is deleted.
#[tauri::command]
async fn remove_games_folder(
    folder: PathBuf,
    app: AppHandle,
    games: State<'_, Arc<Games>>,
) -> Result<(), String> {
    background(&games, move |games| games.remove_folder(&folder)).await??;
    let _ = app.emit("games", ());
    Ok(())
}

/// Free bytes on the drive of a games folder, or null. A network drive may take long.
#[tauri::command]
async fn folder_space(
    folder: PathBuf,
    games: State<'_, Arc<Games>>,
) -> Result<Option<u64>, String> {
    background(&games, move |games| games.space_of(&folder)).await
}

/// The drive of a folder with games, or null. A network drive may take long.
#[tauri::command]
async fn drive_of(
    folder: PathBuf,
    games: State<'_, Arc<Games>>,
) -> Result<Option<DriveSpace>, String> {
    background(&games, move |games| games.drive_of(&folder)).await
}

/// Bytes that a game takes on its drive, or null.
#[tauri::command]
async fn game_size(id: String, games: State<'_, Arc<Games>>) -> Result<Option<u64>, String> {
    background(&games, move |games| games.size_of(&id)).await
}

/// Returns at once. How it goes is part of `games`.
#[tauri::command]
fn install(
    id: String,
    title: String,
    version: Option<String>,
    folder: Option<PathBuf>,
    shortcuts: Option<Places>,
    app: AppHandle,
    games: State<'_, Arc<Games>>,
) -> Result<(), String> {
    games.prepare_with(&id, &title, version, folder, shortcuts)?;
    let _ = app.emit("games", ());
    tauri::async_runtime::spawn(async move {
        let games = app.state::<Arc<Games>>();
        games.install(&app.state::<Arc<Connection>>(), &id).await;
    });
    Ok(())
}

/// Updates an installed game, or goes on with a failed update. Returns at once. What is loaded
/// is decided by the server's list, `version` is only shown.
#[tauri::command]
fn update(
    id: String,
    version: Option<String>,
    app: AppHandle,
    games: State<'_, Arc<Games>>,
) -> Result<(), String> {
    games.prepare_update(&id, version)?;
    let _ = app.emit("games", ());
    tauri::async_runtime::spawn(async move {
        let games = app.state::<Arc<Games>>();
        games.install(&app.state::<Arc<Connection>>(), &id).await;
    });
    Ok(())
}

#[tauri::command]
async fn cancel_install(
    id: String,
    games: State<'_, Arc<Games>>,
    orders: State<'_, Arc<Orders>>,
) -> Result<(), String> {
    orders.cancelled_here(&id);
    background(&games, move |games| games.cancel(&id)).await
}

#[tauri::command]
async fn uninstall(id: String, games: State<'_, Arc<Games>>) -> Result<(), String> {
    games.uninstall(&id).await
}

/// Returns at once. How it goes is part of `games`.
#[tauri::command]
async fn move_game(
    id: String,
    folder: PathBuf,
    app: AppHandle,
    games: State<'_, Arc<Games>>,
) -> Result<(), String> {
    background(&games, move |games| games.prepare_move(&id, &folder)).await??;
    let _ = app.emit("games", ());
    let games = games.inner().clone();
    tauri::async_runtime::spawn_blocking(move || games.run_moves());
    Ok(())
}

#[tauri::command]
fn cancel_move(id: String, games: State<'_, Arc<Games>>) {
    games.cancel_move(&id);
}

#[tauri::command]
async fn shortcuts_of(id: String, games: State<'_, Arc<Games>>) -> Result<Places, String> {
    background(&games, move |games| games.shortcuts_of(&id)).await?
}

#[tauri::command]
async fn set_shortcuts(
    id: String,
    places: Places,
    games: State<'_, Arc<Games>>,
) -> Result<(), String> {
    background(&games, move |games| games.set_shortcuts(&id, places)).await?
}

/// Why a link did not start its game, once.
#[tauri::command]
fn start_problem(problems: State<'_, shell::StartProblems>) -> Option<shell::StartProblem> {
    problems.take()
}

#[tauri::command]
async fn programs_of(id: String, games: State<'_, Arc<Games>>) -> Result<Vec<String>, String> {
    background(&games, move |games| games.programs(&id)).await?
}

#[tauri::command]
async fn choose_program(
    id: String,
    program: String,
    games: State<'_, Arc<Games>>,
) -> Result<(), String> {
    background(&games, move |games| games.choose_program(&id, &program)).await?
}

/// Asks the server again how an installed game starts.
#[tauri::command]
async fn refresh_starts(
    id: String,
    games: State<'_, Arc<Games>>,
    connection: State<'_, Arc<Connection>>,
) -> Result<(), String> {
    games.refresh_starts(&connection, &id).await
}

#[tauri::command]
async fn start(
    id: String,
    entry: Option<Choice>,
    games: State<'_, Arc<Games>>,
) -> Result<(), String> {
    background(&games, move |games| games.start(&id, entry)).await?
}

#[derive(Serialize)]
struct Remoting {
    enabled: bool,
    problem: Option<String>,
}

/// Whether installing from the web is on, and what is in its way.
#[tauri::command]
fn remote(orders: State<'_, Arc<Orders>>) -> Remoting {
    Remoting {
        enabled: orders.enabled(),
        problem: orders.problem(),
    }
}

#[tauri::command]
async fn set_remote(enabled: bool, orders: State<'_, Arc<Orders>>) -> Result<(), String> {
    match enabled {
        true => orders.switch_on(),
        false => {
            orders.switch_off().await;
            Ok(())
        }
    }
}

/// Whether Archieve starts with the computer, as the system has it. Async, as are all that ask
/// the system, so that the window's thread is not held up.
#[tauri::command]
async fn autostart(app: AppHandle) -> bool {
    shell::App(app).autostart_enabled()
}

#[tauri::command]
async fn set_autostart(enabled: bool, app: AppHandle) -> Result<(), String> {
    shell::App(app).autostart(enabled).map_err(|_| {
        "Der Start zusammen mit deinem Computer lässt sich nicht ändern. Bitte versuche es noch einmal."
            .into()
    })
}

/// The version of the client, and how updating it is going.
#[tauri::command]
fn renewal(renewal: State<'_, Arc<Renewal>>) -> renewal::Status {
    renewal.status()
}

/// Installs the new version of the client right away, if that cuts nothing off.
#[tauri::command]
async fn renew(renewal: State<'_, Arc<Renewal>>) -> Result<(), String> {
    let renewal = renewal.inner().clone();
    tauri::async_runtime::spawn_blocking(move || renewal.apply_now())
        .await
        .map_err(|_| "Das hat nicht geklappt. Bitte versuche es noch einmal.")?
}

/// Whether the window plays music or a video.
#[tauri::command]
fn set_playing(playing: bool, renewal: State<'_, Arc<Renewal>>) {
    renewal.set_playing(playing);
}

/// Where shortcuts go. A folder that the system does not name is left out.
fn shortcut_places(app: &AppHandle, data: &Path) -> Shortcuts {
    let paths = app.path();
    let menu = paths.data_dir().ok().map(|folder| match cfg!(windows) {
        true => folder.join("Microsoft/Windows/Start Menu/Programs/Archieve"),
        false => folder.join("applications"),
    });
    Shortcuts::new(paths.desktop_dir().ok(), menu, data.join("shortcuts"))
}

/// Pictures, music and videos: "archieve://localhost/api/games/…/cover" is fetched from the server, with the user's session.
fn media(
    context: UriSchemeContext<'_, Wry>,
    request: Request<Vec<u8>>,
    responder: UriSchemeResponder,
) {
    let app = context.app_handle().clone();
    tauri::async_runtime::spawn(async move {
        let path = request.uri().path_and_query().map_or("", |p| p.as_str());
        let range = request
            .headers()
            .get(header::RANGE)
            .and_then(|v| v.to_str().ok());
        // Pictures of installed games are on this computer, so they also show without the server.
        if let Some(id) = request.uri().path().strip_prefix("/installed/") {
            let response = match app.state::<Arc<Games>>().picture(id) {
                Some((kind, bytes)) => Response::builder()
                    .header(header::CONTENT_TYPE, kind)
                    .body(bytes),
                None => Response::builder()
                    .status(StatusCode::NOT_FOUND)
                    .body(Vec::new()),
            };
            responder.respond(response.expect("the headers are valid"));
            return;
        }
        let response = match app.state::<Arc<Connection>>().media(path, range).await {
            Some(media) => {
                let mut response = Response::builder()
                    .status(media.status)
                    .header(header::CONTENT_TYPE, media.kind)
                    .header(header::ACCEPT_RANGES, "bytes")
                    // The address changes with the picture.
                    .header(
                        header::CACHE_CONTROL,
                        "private, max-age=31536000, immutable",
                    );
                if let Some(range) = media.range {
                    response = response.header(header::CONTENT_RANGE, range);
                }
                response.body(media.bytes)
            }
            None => Response::builder()
                .status(StatusCode::NOT_FOUND)
                .body(Vec::new()),
        };
        responder.respond(response.expect("the headers are valid"));
    });
}

fn main() {
    let app = tauri::Builder::default()
        // Has to be the first one. A second start shows the window, or starts the game of a link.
        .plugin(tauri_plugin_single_instance::init(|app, arguments, _| {
            if let Some(id) = shortcuts::link_in(arguments.iter()) {
                let app = app.clone();
                tauri::async_runtime::spawn_blocking(move || shell::start_linked(&app, id));
            } else if !arguments.iter().any(|a| a == shell::HIDDEN) {
                shell::show(app);
            }
        }))
        .plugin(
            tauri_plugin_autostart::Builder::new()
                .args([shell::HIDDEN])
                .build(),
        )
        .plugin(tauri_plugin_notification::init())
        // Opens links to other websites in the browser.
        .plugin(tauri_plugin_opener::init())
        .plugin(tauri_plugin_dialog::init())
        // Only inside the window, and separate from the links that the system opens.
        .register_asynchronous_uri_scheme_protocol("archieve", media)
        .invoke_handler(tauri::generate_handler![
            server,
            connect,
            disconnect,
            request,
            part,
            download,
            downloads,
            set_downloads,
            games,
            free_drives,
            add_games_folder,
            pick_folder,
            change_games_folder,
            set_default_folder,
            remove_games_folder,
            folder_space,
            drive_of,
            game_size,
            install,
            update,
            cancel_install,
            uninstall,
            shortcuts_of,
            set_shortcuts,
            start_problem,
            move_game,
            cancel_move,
            programs_of,
            choose_program,
            refresh_starts,
            start,
            remote,
            set_remote,
            autostart,
            set_autostart,
            renewal,
            renew,
            set_playing
        ])
        .on_window_event(shell::window_event)
        .setup(|app| {
            let folder = app.path().app_local_data_dir()?;
            let connection = Arc::new(Connection::load(folder.join("connection.json")));
            app.manage(connection.clone());
            let downloads = Arc::new(Downloads::load(&folder));
            app.manage(downloads.clone());
            let renewal = Arc::new(Renewal::load(
                folder.join("renewal"),
                renewal::BUILD,
                connection.clone(),
                downloads.clone(),
                shell::App(app.handle().clone()),
            ));
            let link = shortcuts::link_in(std::env::args());
            // A new version that is already here goes in before anything shows. Not when a
            // game was clicked, as the click would be lost.
            if link.is_none()
                && renewal.apply_at_start(std::env::args().any(|a| a == shell::HIDDEN))
            {
                std::process::exit(0);
            }
            app.manage(renewal.clone());
            let wake = Arc::new(Notify::new());
            let (window, agent) = (app.handle().clone(), wake.clone());
            let games = Games::load(&folder, downloads, move || {
                let _ = window.emit("games", ());
                agent.notify_one();
            });
            let games = Arc::new(games.with_shortcuts(shortcut_places(app.handle(), &folder)));
            app.manage(games.clone());
            app.manage(shell::StartProblems::default());
            let tidied = games.clone();
            tauri::async_runtime::spawn_blocking(move || tidied.clear_leftovers(None));
            let host = shell::App(app.handle().clone());
            let orders = Arc::new(Orders::load(&folder, games, connection, wake, host));
            app.manage(orders.clone());
            shell::open(app.handle());
            tauri::async_runtime::spawn(async move { orders.run().await });
            let app = app.handle().clone();
            tauri::async_runtime::spawn(async move {
                // Before the renewal, which could install a new version right away.
                if let Some(id) = link {
                    let start = move || shell::start_linked(&app, id);
                    let _ = tauri::async_runtime::spawn_blocking(start).await;
                }
                renewal.run().await;
            });
            Ok(())
        })
        .build(tauri::generate_context!())
        .expect("Archieve could not start");
    app.run(|app, event| {
        // Quitting Archieve is the moment to install a new version without anyone noticing.
        if let tauri::RunEvent::Exit = event
            && let Some(renewal) = app.try_state::<Arc<Renewal>>()
        {
            renewal.apply_on_exit();
        }
        // A click on the icon in the dock brings a hidden window back.
        #[cfg(target_os = "macos")]
        if let tauri::RunEvent::Reopen { .. } = event {
            shell::show(app);
        }
    });
}
