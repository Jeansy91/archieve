use std::sync::atomic::{AtomicBool, Ordering};

use super::*;
use crate::{
    connection::tests::serve,
    downloads::{Downloads, Settings},
    games::tests::{ID, Remote, Setup, respond},
};

const ORDER: &str = "0f";

/// The part of the server that knows this computer.
#[derive(Default)]
struct Server {
    orders: Vec<Value>,
    revision: u32,
    device: String,
    /// An older server.
    old: bool,
    /// Every poll is answered with this status.
    broken: Option<u16>,
    /// Reports are answered with this status.
    refuses: Option<u16>,
    registered: Vec<Value>,
    polls: usize,
    reports: Vec<(String, Value)>,
    deleted: usize,
}

fn answer(status: u16, body: &str) -> Vec<u8> {
    format!(
        "HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
        body.len()
    )
    .into_bytes()
}

impl Server {
    fn respond(&mut self, request: &str) -> Vec<u8> {
        let mut words = request.split(' ');
        let (method, path) = (words.next().unwrap(), words.next().unwrap());
        let body = request.split_once("\r\n\r\n").map_or("", |(_, body)| body);
        let body: Value = serde_json::from_str(body).unwrap_or_default();
        match (method, path) {
            _ if self.old => answer(404, ""),
            ("PUT", "/api/device") => {
                self.registered.push(body);
                answer(200, &json!({ "id": self.device }).to_string())
            }
            ("DELETE", "/api/device") => {
                self.deleted += 1;
                answer(204, "")
            }
            ("GET", _) => {
                self.polls += 1;
                if let Some(status) = self.broken {
                    return answer(status, "");
                }
                // Answers at once, unlike a real server.
                let list = json!({
                    "device": self.device,
                    "revision": self.revision.to_string(),
                    "orders": self.orders,
                });
                answer(200, &list.to_string())
            }
            ("PUT", _) => {
                if let Some(status) = self.refuses {
                    return answer(status, "");
                }
                let id = path.rsplit('/').next().unwrap().to_owned();
                if matches!(body["state"].as_str(), Some("done" | "failed")) {
                    self.orders.retain(|o| o["id"] != id);
                    self.revision += 1;
                }
                self.reports.push((id, body));
                answer(204, "")
            }
            _ => answer(404, ""),
        }
    }

    fn order(&mut self, id: &str, game: &str, folder: Option<&Path>) {
        let folder = folder.map(|f| f.to_string_lossy().into_owned());
        self.orders
            .push(json!({ "id": id, "gameId": game, "title": "Webspiel", "folder": folder }));
        self.revision += 1;
    }

    fn withdraw(&mut self) {
        self.orders.clear();
        self.revision += 1;
    }

    fn states(&self, order: &str) -> Vec<String> {
        let mut states: Vec<String> = (self.reports.iter())
            .filter(|(id, _)| id == order)
            .map(|(_, body)| body["state"].as_str().unwrap().to_owned())
            .collect();
        states.dedup();
        states
    }

    fn error(&self) -> &str {
        self.reports.last().unwrap().1["error"].as_str().unwrap()
    }
}

#[derive(Default)]
struct Seen {
    autostart: AtomicBool,
    no_autostart: AtomicBool,
    notified: Mutex<Vec<String>>,
}

struct Fake(Arc<Seen>);

impl Host for Fake {
    fn autostart(&self, on: bool) -> Result<(), ()> {
        if self.0.no_autostart.load(Ordering::Relaxed) {
            return Err(());
        }
        self.0.autostart.store(on, Ordering::Relaxed);
        Ok(())
    }

    fn autostart_enabled(&self) -> bool {
        self.0.autostart.load(Ordering::Relaxed)
    }

    fn notify(&self, _: &str, body: &str) {
        self.0.notified.lock().unwrap().push(body.into());
    }

    fn changed(&self) {}

    fn games_changed(&self) {}
}

struct World {
    setup: Setup,
    server: Arc<Mutex<Server>>,
    /// The files of games are not sent, so an installation stays on its way.
    stuck: Arc<AtomicBool>,
    seen: Arc<Seen>,
    connection: Arc<Connection>,
    downloads: Arc<Downloads>,
    orders: Arc<Orders>,
    task: Option<tokio::task::JoinHandle<()>>,
}

impl World {
    async fn new() -> Self {
        let mut setup = Setup::new().await;
        setup.hurry();
        setup.package("v1", false, &[("a.txt", b"eins")]);
        let server = Arc::new(Mutex::new(Server {
            device: "d1".into(),
            ..Server::default()
        }));
        let stuck = Arc::new(AtomicBool::new(false));
        let (games, devices, held): (Arc<Mutex<Remote>>, _, _) =
            (setup.remote.clone(), server.clone(), stuck.clone());
        let address = serve(move |request| {
            let path = request.split(' ').nth(1).unwrap_or_default();
            if path.starts_with("/api/device") {
                return devices.lock().unwrap().respond(request);
            }
            if path.contains("/file?") && held.load(Ordering::Relaxed) {
                return answer(503, "");
            }
            respond(&games, request)
        })
        .await;
        let connection = Connection::load(setup.root.join("data/connection.json"));
        connection.connect(&address).await.unwrap();
        // A session, as after signing in.
        let file = setup.root.join("data/connection.json");
        let saved = json!({ "server": format!("http://{address}"), "session": "geheim" });
        write_json(&file, &saved).unwrap();
        let connection = Arc::new(Connection::load(file));
        let seen = Arc::new(Seen::default());
        let orders = Arc::new(Self::agent(&setup, &connection, &seen));
        let downloads = setup.downloads();
        Self {
            downloads,
            setup,
            server,
            stuck,
            seen,
            connection,
            orders,
            task: None,
        }
    }

    fn agent(setup: &Setup, connection: &Arc<Connection>, seen: &Arc<Seen>) -> Orders {
        let mut orders = Orders::load(
            &setup.root.join("data"),
            setup.games.clone(),
            connection.clone(),
            Arc::default(),
            Fake(seen.clone()),
        );
        let ms = Duration::from_millis;
        orders.timing = Timing {
            tick: ms(10),
            progress: ms(20),
            refresh: ms(60_000),
            old: ms(100),
            retry: ms(20),
            longest: ms(80),
            gap: ms(10),
            slow: ms(40),
            space: ms(1000),
            lost: ms(20),
        };
        orders
    }

    fn run(&mut self) {
        let orders = self.orders.clone();
        self.task = Some(tokio::spawn(async move { orders.run().await }));
    }

    fn start(&mut self) {
        self.orders.switch_on().unwrap();
        self.run();
    }

    /// As if the app was closed and opened again.
    async fn restart(&mut self) {
        self.task.take().unwrap().abort();
        tokio::time::sleep(Duration::from_millis(50)).await;
        // The agent and installations that still run hold the old ones.
        self.setup.restart();
        self.setup.hurry();
        self.orders = Arc::new(Self::agent(&self.setup, &self.connection, &self.seen));
        self.run();
    }

    fn server(&self) -> std::sync::MutexGuard<'_, Server> {
        self.server.lock().unwrap()
    }

    fn installed(&self) -> bool {
        self.setup.games.installed().contains(&ID.to_owned())
    }

    fn notified(&self) -> Vec<String> {
        self.seen.notified.lock().unwrap().clone()
    }

    fn begun(&self) -> usize {
        self.orders.saved.lock().unwrap().begun.len()
    }

    async fn until(&self, what: &str, done: impl Fn(&Self) -> bool) {
        for _ in 0..1000 {
            if done(self) {
                return;
            }
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
        panic!("never happened: {what}");
    }
}

async fn pause(milliseconds: u64) {
    tokio::time::sleep(Duration::from_millis(milliseconds)).await;
}

#[test]
fn only_begun_orders_of_the_same_device_are_cancelled() {
    let mut saved = Saved {
        device: Some("d1".into()),
        begun: [("01".into(), "a1".into()), ("02".into(), "b2".into())].into(),
        ..Saved::default()
    };
    let listed = [Order {
        id: "02".into(),
        game_id: "b2".into(),
        title: String::new(),
        folder: None,
    }];
    assert_eq!(saved.cancelled(&listed), [("01".into(), "a1".into())]);
    assert!(!saved.adopt("d1"));
    assert!(saved.adopt("d2"));
    assert!(saved.cancelled(&[]).is_empty());
    assert!(saved.began("a1"));
}

#[test]
fn progress_is_not_told_too_often() {
    let loading = |done| Report {
        done,
        total: 10,
        ..Report::new("loading")
    };
    let long = Duration::from_secs(60);
    let sent = (loading(1), Instant::now());
    assert!(loading(1).is_due(None, long));
    assert!(!loading(2).is_due(Some(&sent), long));
    assert!(loading(2).is_due(Some(&sent), Duration::ZERO));
    assert!(!loading(1).is_due(Some(&sent), Duration::ZERO));
    assert!(Report::new("unpacking").is_due(Some(&sent), long));
}

#[tokio::test]
async fn an_order_is_installed_and_reported() {
    let mut world = World::new().await;
    let folder = world.setup.folder.clone();
    world.server().order(ORDER, ID, Some(&folder));
    world.start();
    world
        .until("done", |w| {
            w.server().states(ORDER).last().is_some_and(|s| s == "done")
        })
        .await;
    assert!(world.installed());
    assert_eq!(world.notified(), [INSTALLING, INSTALLED]);
    assert_eq!(world.begun(), 0);
    // The new game is told to the server.
    world
        .until("registered again", |w| {
            w.server()
                .registered
                .last()
                .is_some_and(|r| r["games"][0] == ID)
        })
        .await;
    let first = world.server().registered[0].clone();
    assert_eq!(first["system"], SYSTEM);
    assert_eq!(first["folders"][0]["isDefault"], true);
    assert!(first["folders"][0]["free"].as_u64().is_some());
    assert!(!first["name"].as_str().unwrap().is_empty());

    // An order for what is there already is done at once.
    world.server().order("1f", ID, None);
    world
        .until("done", |w| w.server().states("1f") == ["done"])
        .await;
}

#[tokio::test]
async fn a_folder_that_is_not_listed_is_refused() {
    let mut world = World::new().await;
    let foreign = world.setup.root.join("elsewhere");
    world.server().order(ORDER, ID, Some(&foreign));
    world.start();
    world
        .until("failed", |w| w.server().states(ORDER) == ["failed"])
        .await;
    assert!(world.server().error().contains("Diesen Ordner gibt es"));
    assert!(!foreign.exists());
    assert_eq!(world.notified(), [FAILED]);
}

#[tokio::test]
async fn a_withdrawn_order_cancels_what_it_began() {
    let mut world = World::new().await;
    world.stuck.store(true, Ordering::Relaxed);
    world.server().order(ORDER, ID, None);
    world.start();
    world.until("begun", |w| w.begun() == 1).await;
    // An error says nothing about the orders.
    world.server().broken = Some(500);
    world.server().withdraw();
    pause(200).await;
    assert!(world.setup.shown(ID).is_some());
    world.server().broken = None;
    world
        .until("cancelled", |w| w.setup.shown(ID).is_none())
        .await;
    assert!(!world.setup.workshop().exists());
    assert_eq!(world.begun(), 0);
}

#[tokio::test]
async fn an_installation_of_the_user_is_never_cancelled() {
    let mut world = World::new().await;
    world.stuck.store(true, Ordering::Relaxed);
    world.setup.games.prepare(ID, "Meins", None, None).unwrap();
    let (games, connection) = (world.setup.games.clone(), world.connection.clone());
    // Waits for its turn, as long as nothing runs it.
    world.server().order(ORDER, ID, None);
    world.start();
    world
        .until("tracked", |w| w.server().states(ORDER) == ["waiting"])
        .await;
    world.server().withdraw();
    pause(200).await;
    assert!(world.setup.shown(ID).is_some());
    assert!(world.notified().is_empty());
    games.cancel(ID);
    games.install(&connection, ID).await;
}

#[tokio::test]
async fn orders_of_another_device_are_not_cancelled() {
    let mut world = World::new().await;
    world.stuck.store(true, Ordering::Relaxed);
    world.server().order(ORDER, ID, None);
    world.start();
    world.until("begun", |w| w.begun() == 1).await;
    {
        let mut server = world.server();
        server.device = "d2".into();
        server.withdraw();
    }
    world.until("adopted", |w| w.begun() == 0).await;
    pause(200).await;
    assert!(world.setup.shown(ID).is_some());
    world.setup.games.cancel(ID);
}

#[tokio::test]
async fn cancelling_here_is_told_and_retrying_works() {
    let mut world = World::new().await;
    world.stuck.store(true, Ordering::Relaxed);
    world.server().order(ORDER, ID, None);
    world.start();
    world.until("begun", |w| w.begun() == 1).await;
    world.setup.games.cancel(ID);
    world
        .until("failed", |w| {
            w.server()
                .states(ORDER)
                .last()
                .is_some_and(|s| s == "failed")
        })
        .await;
    assert_eq!(world.server().error(), CANCELLED_HERE);
    world.until("forgotten", |w| w.begun() == 0).await;
    // "Try again" in the browser.
    world.stuck.store(false, Ordering::Relaxed);
    world.server().order(ORDER, ID, None);
    world.until("installed", World::installed).await;
    world
        .until("done", |w| {
            w.server().states(ORDER).last().is_some_and(|s| s == "done")
        })
        .await;
    // Only the first start is announced.
    assert_eq!(world.notified(), [INSTALLING, FAILED, INSTALLED]);
}

#[tokio::test]
async fn cancelling_here_ends_the_say_of_the_order() {
    let mut world = World::new().await;
    world.stuck.store(true, Ordering::Relaxed);
    world.server().order(ORDER, ID, None);
    world.start();
    world.until("begun", |w| w.begun() == 1).await;
    world.server().refuses = Some(503);
    world.orders.cancelled_here(ID);
    world.setup.games.cancel(ID);
    world
        .until("cancelled", |w| w.setup.shown(ID).is_none())
        .await;
    // The end arrives after a restart, and nothing begins again.
    world.restart().await;
    pause(100).await;
    world.server().refuses = None;
    world
        .until("failed", |w| {
            w.server()
                .states(ORDER)
                .last()
                .is_some_and(|s| s == "failed")
        })
        .await;
    assert_eq!(world.server().error(), CANCELLED_HERE);
    pause(100).await;
    assert!(world.setup.shown(ID).is_none());

    // Started by hand before the server knows, then withdrawn.
    world.server().order("1f", ID, None);
    world.until("begun", |w| w.begun() == 1).await;
    world.server().refuses = Some(503);
    world.orders.cancelled_here(ID);
    world.setup.games.cancel(ID);
    world
        .until("cancelled", |w| w.setup.shown(ID).is_none())
        .await;
    world.setup.games.prepare(ID, "Meins", None, None).unwrap();
    world.restart().await;
    pause(100).await;
    world.server().withdraw();
    pause(200).await;
    assert!(world.setup.shown(ID).is_some());
    assert_eq!(world.begun(), 0);
    world.setup.games.cancel(ID);
}

#[tokio::test]
async fn what_is_left_is_forgotten_with_the_installation() {
    let mut world = World::new().await;
    world.stuck.store(true, Ordering::Relaxed);
    world.server().order(ORDER, ID, None);
    world.start();
    world.until("begun", |w| w.begun() == 1).await;
    {
        let mut server = world.server();
        server.device = "d2".into();
        server.withdraw();
    }
    let left = |w: &World| w.orders.saved.lock().unwrap().left.len();
    world.until("left", |w| left(w) == 1).await;
    world.setup.games.cancel(ID);
    world.until("forgotten", |w| left(w) == 0).await;
}

#[tokio::test]
async fn a_list_that_is_too_long_counts_for_nothing() {
    let mut world = World::new().await;
    world.stuck.store(true, Ordering::Relaxed);
    world.server().order(ORDER, ID, None);
    world.start();
    world.until("begun", |w| w.begun() == 1).await;
    {
        let mut server = world.server();
        server.withdraw();
        for n in 0..=MOST_ORDERS {
            server.order(&format!("a{n:x}"), ID, None);
        }
    }
    world
        .until("problem", |w| {
            w.orders.problem().as_deref() == Some(UNREACHABLE)
        })
        .await;
    assert!(world.setup.shown(ID).is_some());
    assert_eq!(world.begun(), 1);
    world.setup.games.cancel(ID);
}

#[tokio::test]
async fn a_title_of_an_order_is_cleaned() {
    let mut world = World::new().await;
    world.stuck.store(true, Ordering::Relaxed);
    world.server().order(ORDER, ID, None);
    world.server().orders[0]["title"] = format!("A\r\n\u{7}{}", "ü".repeat(300)).into();
    world.start();
    world.until("begun", |w| w.begun() == 1).await;
    let title = json!(world.setup.shown(ID).unwrap())["title"].clone();
    assert_eq!(title, format!("A{}", "ü".repeat(199)));
    world.setup.games.cancel(ID);
}

#[tokio::test]
async fn a_restart_and_a_lost_server_go_on_by_themselves() {
    let mut world = World::new().await;
    world.stuck.store(true, Ordering::Relaxed);
    world.server().order(ORDER, ID, None);
    world.start();
    world.until("begun", |w| w.begun() == 1).await;
    // Every attempt ends with the server being lost.
    pause(300).await;
    assert!(!world.server().states(ORDER).contains(&"failed".into()));
    world.restart().await;
    pause(100).await;
    world.stuck.store(false, Ordering::Relaxed);
    world.until("installed", World::installed).await;
    world
        .until("done", |w| {
            w.server().states(ORDER).last().is_some_and(|s| s == "done")
        })
        .await;
    assert!(!world.server().states(ORDER).contains(&"failed".into()));
    assert_eq!(world.notified(), [INSTALLING, INSTALLED]);
}

#[tokio::test]
async fn the_end_is_told_until_the_server_takes_it() {
    let mut world = World::new().await;
    world.server().refuses = Some(503);
    world.server().order(ORDER, ID, None);
    world.start();
    world.until("installed", World::installed).await;
    pause(200).await;
    world.server().refuses = None;
    world
        .until("done", |w| w.server().states(ORDER) == ["done"])
        .await;
}

#[tokio::test]
async fn a_server_that_answers_at_once_is_not_asked_without_end() {
    let mut world = World::new().await;
    world.start();
    pause(400).await;
    let polls = world.server().polls;
    assert!((2..=16).contains(&polls), "{polls}");
    world.server().broken = Some(502);
    pause(200).await;
    let before = world.server().polls;
    pause(400).await;
    assert!(world.server().polls - before <= 8);
    assert!(world.orders.problem().is_some());
}

#[tokio::test]
async fn an_older_server_is_named_as_such() {
    let mut world = World::new().await;
    world.server().old = true;
    world.start();
    world
        .until("problem", |w| {
            w.orders.problem().as_deref() == Some(TOO_OLD)
        })
        .await;
    world.server().old = false;
    world.until("fine", |w| w.orders.problem().is_none()).await;
}

#[tokio::test]
async fn switching_off_leaves_the_installation() {
    let mut world = World::new().await;
    world.stuck.store(true, Ordering::Relaxed);
    world.server().order(ORDER, ID, None);
    world.start();
    assert!(world.seen.autostart.load(Ordering::Relaxed));
    world.until("begun", |w| w.begun() == 1).await;
    world.orders.switch_off().await;
    // The user's own setting.
    assert!(world.seen.autostart.load(Ordering::Relaxed));
    assert_eq!(world.server().deleted, 1);
    world.server().withdraw();
    pause(100).await;
    assert!(world.setup.shown(ID).is_some());
    assert!(!world.orders.enabled());
    world.setup.games.cancel(ID);
}

#[tokio::test]
async fn another_server_switches_it_off() {
    let mut world = World::new().await;
    world.start();
    world.until("polled", |w| w.server().polls > 0).await;
    world.connection.disconnect().unwrap();
    world.until("off", |w| !w.orders.enabled()).await;
    assert!(world.seen.autostart.load(Ordering::Relaxed));
}

#[tokio::test]
async fn it_stays_off_without_autostart_or_with_a_damaged_file() {
    let world = World::new().await;
    world.seen.no_autostart.store(true, Ordering::Relaxed);
    assert_eq!(world.orders.switch_on().unwrap_err(), NO_AUTOSTART);
    assert!(!world.orders.enabled());
    fs::write(world.setup.root.join("data/orders.json"), "{\"enabled\":tr").unwrap();
    let orders = World::agent(&world.setup, &world.connection, &world.seen);
    assert!(!orders.enabled());
}

#[tokio::test]
async fn autostart_is_only_taken_back_if_it_was_off() {
    let world = World::new().await;
    // A folder in the place of the file cannot be written over.
    fs::create_dir_all(world.setup.root.join("data/orders.json")).unwrap();
    assert_eq!(world.orders.switch_on().unwrap_err(), NOT_SAVED);
    assert!(!world.seen.autostart.load(Ordering::Relaxed));
    world.seen.autostart.store(true, Ordering::Relaxed);
    assert_eq!(world.orders.switch_on().unwrap_err(), NOT_SAVED);
    assert!(world.seen.autostart.load(Ordering::Relaxed));
    assert!(!world.orders.enabled());
}

#[tokio::test]
async fn a_download_that_waits_for_a_game_is_reported_as_waiting() {
    let mut world = World::new().await;
    let bytes = vec![7; 600_000];
    world.setup.package("big", false, &[("b.bin", &bytes)]);
    // Slow enough to be caught on the way.
    let downloads = world.downloads.clone();
    let allow = |limit| {
        let settings = Settings {
            limit,
            ..Settings::default()
        };
        downloads.set(settings).unwrap();
    };
    allow(Some(100_000));
    world.server().order(ORDER, ID, None);
    world.start();
    let last = |w: &World| w.server().reports.last().map(|r| r.1.clone());
    world
        .until("loading", |w| {
            last(w).is_some_and(|r| r["state"] == "loading")
        })
        .await;
    world.downloads.set_running(true);
    world
        .until("waiting", |w| {
            last(w).is_some_and(|r| r["state"] == "waiting")
        })
        .await;
    let report = last(&world).unwrap();
    assert!(report["done"].as_u64().unwrap() > 0, "{report}");
    assert_eq!(report["total"], 600_004);
    allow(None);
    world.downloads.set_running(false);
    world
        .until("done", |w| {
            w.server().states(ORDER).last().is_some_and(|s| s == "done")
        })
        .await;
}
