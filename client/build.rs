fn main() {
    // Only commands listed here can be allowed in "capabilities".
    let commands = tauri_build::AppManifest::new().commands(&[
        "server",
        "connect",
        "disconnect",
        "request",
        "part",
        "download",
        "games",
        "choose_games_folder",
        "install",
        "update",
        "cancel_install",
        "uninstall",
        "programs_of",
        "choose_program",
        "refresh_starts",
        "start",
    ]);
    tauri_build::try_build(tauri_build::Attributes::new().app_manifest(commands))
        .expect("the build of Tauri failed");
}
