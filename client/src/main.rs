// No console window next to the app on Windows.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod connection;

use connection::{Answer, Connection};
use tauri::{
    Manager, State, UriSchemeContext, UriSchemeResponder, Wry,
    http::{Request, Response, StatusCode, header},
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

/// Pictures: "archieve://localhost/api/games/…/cover" is fetched from the server, with the user's session.
fn picture(
    context: UriSchemeContext<'_, Wry>,
    request: Request<Vec<u8>>,
    responder: UriSchemeResponder,
) {
    let app = context.app_handle().clone();
    tauri::async_runtime::spawn(async move {
        let path = request.uri().path_and_query().map_or("", |p| p.as_str());
        let response = match app.state::<Connection>().picture(path).await {
            Some((kind, bytes)) => Response::builder()
                .header(header::CONTENT_TYPE, kind)
                // The address changes with the picture.
                .header(
                    header::CACHE_CONTROL,
                    "private, max-age=31536000, immutable",
                )
                .body(bytes),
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
        .register_asynchronous_uri_scheme_protocol("archieve", picture)
        .invoke_handler(tauri::generate_handler![
            server, connect, disconnect, request
        ])
        .setup(|app| {
            let folder = app.path().app_local_data_dir()?;
            app.manage(Connection::load(folder.join("connection.json")));
            Ok(())
        })
        .run(tauri::generate_context!())
        .expect("Archieve could not start");
}
