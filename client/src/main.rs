// No console window next to the app on Windows.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod connection;

use connection::{Answer, Connection};
use tauri::{
    AppHandle, Manager, State, UriSchemeContext, UriSchemeResponder, Wry,
    http::{Request, Response, StatusCode, header},
    ipc,
};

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
        .register_asynchronous_uri_scheme_protocol("archieve", media)
        .invoke_handler(tauri::generate_handler![
            server, connect, disconnect, request, part, download
        ])
        .setup(|app| {
            let folder = app.path().app_local_data_dir()?;
            app.manage(Connection::load(folder.join("connection.json")));
            Ok(())
        })
        .run(tauri::generate_context!())
        .expect("Archieve could not start");
}
