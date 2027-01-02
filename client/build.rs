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
        "free_drives",
        "add_games_folder",
        "pick_folder",
        "change_games_folder",
        "set_default_folder",
        "remove_games_folder",
        "folder_space",
        "drive_of",
        "game_size",
        "install",
        "update",
        "cancel_install",
        "uninstall",
        "programs_of",
        "choose_program",
        "refresh_starts",
        "start",
        "remote",
        "set_remote",
        "autostart",
        "set_autostart",
        "renewal",
        "renew",
        "set_playing",
    ]);
    tauri_build::try_build(tauri_build::Attributes::new().app_manifest(commands))
        .expect("the build of Tauri failed");
}
