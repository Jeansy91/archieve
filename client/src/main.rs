// No console window next to the app on Windows.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod connection;
mod drives;
mod games;
mod lzma;
mod programs;
mod remote;
mod unpack;

use std::{path::PathBuf, sync::Arc};

use connection::{Answer, Connection};
use games::{Choice, Games, Overview};
use tauri::{
    AppHandle, Emitter, Manager, State, UriSchemeContext, UriSchemeResponder, Wry,
    http::{Request, Response, StatusCode, header},
    ipc,
};
use tauri_plugin_dialog::DialogExt;

/// The address of the server, or null if none was chosen yet.
#[tauri::command]
fn server(connection: State<'_, Connection>) -> Option<String> {
    connection.server()
}

#[tauri::command]
async fn connect(address: String, connection: State<'_, Connection>) -> Result<(), String> {
    connection.connect(&address).await
}

#[tauri::command]
fn disconnect(connection: State<'_, Connection>) -> Result<(), String> {
    connection.disconnect()
}

/// Null if the server cannot be reached.
#[tauri::command]
async fn request(
    method: String,
    path: String,
    body: Option<serde_json::Value>,
    connection: State<'_, Connection>,
) -> Result<Option<Answer>, String> {
    Ok(connection.request(&method, &path, body).await)
}

/// The bytes of a file from `begin` up to, but not including, `end`.
#[tauri::command]
async fn part(
    path: String,
    begin: u64,
    end: u64,
    connection: State<'_, Connection>,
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
    connection: State<'_, Connection>,
) -> Result<String, String> {
    let folder = app
        .path()
        .download_dir()
        .map_err(|_| "Dein Ordner für Downloads wurde nicht gefunden.")?;
    let file = connection.download(&path, &folder, &name).await?;
    Ok(file.display().to_string())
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

/// Lets the user choose a games folder, in place of `replacing` or as another one.
/// Returns null if they changed their mind.
#[tauri::command]
async fn choose_games_folder(
    replacing: Option<PathBuf>,
    app: AppHandle,
    games: State<'_, Arc<Games>>,
) -> Result<Option<PathBuf>, String> {
    let mut dialog = app
        .dialog()
        .file()
        .set_title("Ordner für deine Spiele wählen");
    if let Some(folder) = replacing.clone().or_else(|| games.folder()) {
        dialog = dialog.set_directory(folder);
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
    let chosen = folder.clone();
    background(&games, move |games| {
        games.choose_folder(chosen, replacing.as_deref())
    })
    .await??;
    let _ = app.emit("games", ());
    Ok(Some(folder))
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

/// Returns at once. How it goes is part of `games`.
#[tauri::command]
fn install(
    id: String,
    title: String,
    version: Option<String>,
    folder: Option<PathBuf>,
    app: AppHandle,
    games: State<'_, Arc<Games>>,
) -> Result<(), String> {
    games.prepare(&id, &title, version, folder)?;
    let _ = app.emit("games", ());
    tauri::async_runtime::spawn(async move {
        let games = app.state::<Arc<Games>>();
        games.install(&app.state::<Connection>(), &id).await;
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
        games.install(&app.state::<Connection>(), &id).await;
    });
    Ok(())
}

#[tauri::command]
async fn cancel_install(id: String, games: State<'_, Arc<Games>>) -> Result<(), String> {
    background(&games, move |games| games.cancel(&id)).await
}

#[tauri::command]
async fn uninstall(id: String, games: State<'_, Arc<Games>>) -> Result<(), String> {
    games.uninstall(&id).await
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
    connection: State<'_, Connection>,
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
        let response = match app.state::<Connection>().media(path, range).await {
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
    tauri::Builder::default()
        // Opens links to other websites in the browser.
        .plugin(tauri_plugin_opener::init())
        .plugin(tauri_plugin_dialog::init())
        .register_asynchronous_uri_scheme_protocol("archieve", media)
        .invoke_handler(tauri::generate_handler![
            server,
            connect,
            disconnect,
            request,
            part,
            download,
            games,
            choose_games_folder,
            set_default_folder,
            remove_games_folder,
            folder_space,
            install,
            update,
            cancel_install,
            uninstall,
            programs_of,
            choose_program,
            refresh_starts,
            start
        ])
        .setup(|app| {
            let folder = app.path().app_local_data_dir()?;
            app.manage(Connection::load(folder.join("connection.json")));
            let window = app.handle().clone();
            app.manage(Arc::new(Games::load(&folder, move || {
                let _ = window.emit("games", ());
            })));
            Ok(())
        })
        .run(tauri::generate_context!())
        .expect("Archieve could not start");
}
