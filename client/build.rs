fn main() {
    // Only commands listed here can be allowed in "capabilities".
    let commands = tauri_build::AppManifest::new().commands(&[
        "server",
        "connect",
        "disconnect",
        "request",
        "part",
        "download",
    ]);
    tauri_build::try_build(tauri_build::Attributes::new().app_manifest(commands))
        .expect("the build of Tauri failed");
}
