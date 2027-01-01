//! The window, the icon next to the clock and what the system does for installing from the web.

use std::{
    panic::{AssertUnwindSafe, catch_unwind},
    sync::Arc,
};

use tauri::{
    AppHandle, Emitter, Manager, Window, WindowEvent,
    menu::{Menu, MenuItem},
    tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent},
};
use tauri_plugin_autostart::ManagerExt;
use tauri_plugin_notification::NotificationExt;

use crate::{
    games::Games,
    orders::{Host, Orders},
    renewal,
};

/// The argument of the start together with the computer.
pub const HIDDEN: &str = "--hidden";
const TRAY: &str = "main";

pub struct App(pub AppHandle);

impl Host for App {
    fn autostart(&self, on: bool) -> Result<(), ()> {
        let autostart = self.0.autolaunch();
        match on {
            true => autostart.enable(),
            false => autostart.disable(),
        }
        .map_err(|_| ())
    }

    fn notify(&self, title: &str, body: &str) {
        let notification = self.0.notification().builder().title(title).body(body);
        let _ = notification.show();
    }

    fn changed(&self) {
        let app = self.0.clone();
        let _ = self.0.run_on_main_thread(move || sync_tray(&app));
        let _ = self.0.emit("remote", ());
    }

    fn games_changed(&self) {
        let _ = self.0.emit("games", ());
    }
}

impl renewal::Host for App {
    fn hidden(&self) -> bool {
        let window = self.0.get_webview_window("main");
        window.is_some_and(|w| matches!(w.is_visible(), Ok(false)))
            && self.0.tray_by_id(TRAY).is_some()
    }

    fn occupied(&self) -> Option<&'static str> {
        self.0.state::<Arc<Games>>().occupied()
    }

    fn changed(&self) {
        let _ = self.0.emit("renewal", ());
    }

    fn quit(&self) {
        self.0.exit(0);
    }
}

pub fn show(app: &AppHandle) {
    if let Some(window) = app.get_webview_window("main") {
        let _ = window.show();
        let _ = window.unminimize();
        let _ = window.set_focus();
    }
}

/// Shows the window at the start, unless Archieve came up together with the computer to wait
/// for orders. Runs on the main thread.
pub fn open(app: &AppHandle) {
    sync_tray(app);
    let enabled = app.state::<Arc<Orders>>().enabled();
    let hidden = enabled && std::env::args().any(|a| a == HIDDEN);
    if !hidden || app.tray_by_id(TRAY).is_none() {
        show(app);
        return;
    }
    // The desktop may still be coming up. Without a place for the icon, the window has to show.
    let app = app.clone();
    std::thread::spawn(move || {
        for _ in 0..60 {
            if tray_visible() {
                return;
            }
            std::thread::sleep(std::time::Duration::from_secs(1));
        }
        show(&app);
    });
}

pub fn window_event(window: &Window, event: &WindowEvent) {
    let WindowEvent::CloseRequested { api, .. } = event else {
        return;
    };
    let app = window.app_handle();
    // Never a process that nobody can see or end.
    if app.state::<Arc<Orders>>().enabled() && app.tray_by_id(TRAY).is_some() && tray_visible() {
        api.prevent_close();
        let _ = window.hide();
    }
}

/// The icon is there as long as the switch is on. Runs on the main thread.
fn sync_tray(app: &AppHandle) {
    let enabled = app.state::<Arc<Orders>>().enabled();
    match (enabled, app.tray_by_id(TRAY)) {
        (true, None) => {
            // Without its library, Linux panics instead of failing.
            let _ = catch_unwind(AssertUnwindSafe(|| add_tray(app)));
        }
        (false, Some(_)) => {
            app.remove_tray_by_id(TRAY);
            // The window may be hidden, and nothing else would bring it back.
            show(app);
        }
        _ => {}
    }
}

fn add_tray(app: &AppHandle) -> tauri::Result<()> {
    let open = MenuItem::with_id(app, "open", "Archieve öffnen", true, None::<&str>)?;
    let quit = MenuItem::with_id(app, "quit", "Beenden", true, None::<&str>)?;
    let mut tray = TrayIconBuilder::with_id(TRAY)
        .tooltip("Archieve")
        .menu(&Menu::with_items(app, &[&open, &quit])?)
        .show_menu_on_left_click(false)
        .on_menu_event(|app, event| match event.id().as_ref() {
            "open" => show(app),
            "quit" => app.exit(0),
            _ => {}
        })
        .on_tray_icon_event(|tray, event| {
            if let TrayIconEvent::Click {
                button: MouseButton::Left,
                button_state: MouseButtonState::Up,
                ..
            } = event
            {
                show(tray.app_handle());
            }
        });
    if let Some(icon) = app.default_window_icon() {
        tray = tray.icon(icon.clone());
    }
    tray.build(app)?;
    Ok(())
}

/// Some Linux desktops have no place for such icons, and take one without showing it.
#[cfg(target_os = "linux")]
fn tray_visible() -> bool {
    let asked = || -> zbus::Result<bool> {
        let bus = zbus::blocking::Connection::session()?;
        let names = zbus::blocking::fdo::DBusProxy::new(&bus)?;
        Ok(names.name_has_owner("org.kde.StatusNotifierWatcher".try_into()?)?)
    };
    asked().unwrap_or(false)
}

#[cfg(not(target_os = "linux"))]
fn tray_visible() -> bool {
    true
}
