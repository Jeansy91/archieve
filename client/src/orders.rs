//! Installing from the web: takes the orders the server has for this computer.
//!
//! An order only names a game and one of the folders of this client. Nothing is ever started,
//! updated or removed because of one.

use std::{
    collections::{BTreeMap, BTreeSet, HashMap, HashSet},
    fs,
    future::Future,
    path::{Path, PathBuf},
    pin::Pin,
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};

use reqwest::Method;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use tokio::sync::{Notify, oneshot, watch};

use crate::{
    connection::{
        Connection, Identity, NOT_SAVED, SIGNED_OUT, UNREACHABLE, problem as server_problem,
        write_json,
    },
    games::{Games, SYSTEM, Status, valid_id},
};

const TOO_OLD: &str = "Dieser Server kann das noch nicht. Aktualisiere ihn zuerst.";
const NOT_SIGNED_IN: &str = "Melde dich an, damit Installationen aus dem Web ankommen.";
const NO_SERVER: &str = "Wähle zuerst deinen Server.";
const NO_AUTOSTART: &str = "Archieve lässt sich nicht beim Start deines Computers eintragen. Installationen aus dem Web bleiben aus.";
const CANCELLED_HERE: &str = "Am PC abgebrochen.";
const INSTALLING: &str = "Wird installiert, gestartet aus dem Web.";
const INSTALLED: &str = "Ist installiert und bereit zum Spielen.";
const FAILED: &str = "Die Installation hat nicht geklappt.";
/// So many orders are remembered as announced.
const REMEMBERED: usize = 200;
/// The server never lists more orders. A longer list is not cut, as the rest would count as gone.
const MOST_ORDERS: usize = 200;
const LONGEST_TITLE: usize = 200;

/// What the agent needs from the app around it.
pub trait Host: Send + Sync + 'static {
    /// Changes whether Archieve starts with the computer.
    fn autostart(&self, on: bool) -> Result<(), ()>;
    fn autostart_enabled(&self) -> bool;
    fn notify(&self, title: &str, body: &str);
    /// What `state` shows has changed.
    fn changed(&self);
    /// An installation was noted, so the window should look again.
    fn games_changed(&self);
}

#[derive(Clone, Copy)]
struct Timing {
    /// How often it is looked at what is due.
    tick: Duration,
    /// Between two reports of progress.
    progress: Duration,
    /// Between two registrations without a change.
    refresh: Duration,
    /// Before an older server is asked again.
    old: Duration,
    /// The first pause after a failure, and the longest.
    retry: Duration,
    longest: Duration,
    /// Between the starts of two polls, and after an answer that came at once without news.
    gap: Duration,
    slow: Duration,
    /// How long the free space of a folder may take.
    space: Duration,
    /// The first pause before an installation that lost the server goes on.
    lost: Duration,
}

impl Default for Timing {
    fn default() -> Self {
        let seconds = Duration::from_secs;
        Self {
            tick: seconds(2),
            progress: seconds(2),
            refresh: seconds(600),
            old: seconds(300),
            retry: seconds(5),
            longest: seconds(60),
            gap: seconds(1),
            slow: seconds(5),
            space: seconds(5),
            lost: seconds(30),
        }
    }
}

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
struct Saved {
    enabled: bool,
    /// The server the user agreed to.
    server: Option<String>,
    device: Option<String>,
    /// Order to game, for the installations that an order began. Only those may be cancelled.
    begun: BTreeMap<String, String>,
    /// Games whose unfinished installation was begun by an order that is over.
    left: BTreeSet<String>,
    /// Orders whose installation was cancelled here, until the server knows. They only are
    /// reported, never begun or cancelled.
    stopped: BTreeSet<String>,
    /// Orders whose installation was already announced.
    announced: Vec<String>,
}

impl Saved {
    /// Orders of another device are not cancelled anymore.
    fn adopt(&mut self, device: &str) -> bool {
        if self.device.as_deref() == Some(device) {
            return false;
        }
        self.device = Some(device.into());
        self.stopped.clear();
        self.left
            .extend(std::mem::take(&mut self.begun).into_values());
        true
    }

    fn began(&self, game: &str) -> bool {
        self.left.contains(game) || self.begun.values().any(|g| g == game)
    }

    /// The begun installations whose order is gone.
    fn cancelled(&self, listed: &[Order]) -> Vec<(String, String)> {
        (self.begun.iter())
            .filter(|(order, _)| !listed.iter().any(|o| o.id == **order))
            .map(|(order, game)| (order.clone(), game.clone()))
            .collect()
    }
}

#[derive(Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Order {
    id: String,
    game_id: String,
    title: String,
    folder: Option<String>,
}

#[derive(Deserialize)]
struct List {
    device: String,
    revision: String,
    orders: Vec<Order>,
}

#[derive(Clone, PartialEq, Debug, Serialize)]
struct Report {
    state: &'static str,
    done: u64,
    total: u64,
    error: Option<String>,
}

impl Report {
    fn new(state: &'static str) -> Self {
        Self {
            state,
            done: 0,
            total: 0,
            error: None,
        }
    }

    fn is_final(&self) -> bool {
        matches!(self.state, "done" | "failed")
    }

    /// Whether it is to be sent, `since` the last one that was taken.
    fn is_due(&self, sent: Option<&(Report, Instant)>, progress: Duration) -> bool {
        match sent {
            None => true,
            Some((sent, at)) => {
                sent.state != self.state || (sent != self && at.elapsed() >= progress)
            }
        }
    }
}

/// An order that is being worked on.
struct Track {
    order: Order,
    now: Report,
    sent: Option<(Report, Instant)>,
    /// No report before this, after one that failed.
    not_before: Instant,
    failures: u32,
    /// Since when nothing more is said about it: the server took the end, or does not know it.
    settled: Option<u64>,
    /// When an installation that lost the server goes on, and how often it did.
    again: Option<Instant>,
    lost: u32,
    /// The most that was loaded. Only beyond it, the pauses begin short again.
    furthest: u64,
}

impl Track {
    fn new(order: Order) -> Self {
        Self {
            order,
            now: Report::new("waiting"),
            sent: None,
            not_before: Instant::now(),
            failures: 0,
            settled: None,
            again: None,
            lost: 0,
            furthest: 0,
        }
    }
}

/// What the agent only knows while it runs.
#[derive(Default)]
struct Memory {
    who: Option<Identity>,
    /// The active orders of the last answer.
    orders: Vec<Order>,
    tracks: HashMap<String, Track>,
    /// Games whose installation is stopping, as their order is gone.
    cancelling: HashSet<String>,
    said: HashSet<(String, &'static str)>,
    /// Counts polls and settled orders, to tell which came first.
    count: u64,
    /// The last poll was answered.
    reachable: bool,
}

impl Memory {
    fn forget_server(&mut self) {
        self.orders.clear();
        self.tracks.clear();
        self.reachable = false;
    }
}

/// What the server knows about this computer, apart from the free space.
#[derive(Clone, PartialEq)]
struct Signature {
    folders: Vec<PathBuf>,
    default: Option<PathBuf>,
    games: Vec<String>,
}

enum Refused {
    Old,
    SignedOut,
    Other(String),
}

type Poll<'a> = Pin<Box<dyn Future<Output = Option<(u16, String)>> + Send + 'a>>;

pub struct Orders {
    file: PathBuf,
    saved: Mutex<Saved>,
    problem: Mutex<Option<String>>,
    switched: watch::Sender<()>,
    /// Woken when something about the games changed.
    wake: Arc<Notify>,
    games: Arc<Games>,
    connection: Arc<Connection>,
    host: Box<dyn Host>,
    /// Folders whose free space is being asked for.
    asking: Arc<Mutex<HashSet<PathBuf>>>,
    timing: Timing,
}

impl Orders {
    pub fn load(
        folder: &Path,
        games: Arc<Games>,
        connection: Arc<Connection>,
        wake: Arc<Notify>,
        host: impl Host,
    ) -> Self {
        let file = folder.join("orders.json");
        // A damaged file means off.
        let saved = fs::read(&file)
            .ok()
            .and_then(|bytes| serde_json::from_slice(&bytes).ok())
            .unwrap_or_default();
        Self {
            file,
            saved: Mutex::new(saved),
            problem: Mutex::default(),
            switched: watch::channel(()).0,
            wake,
            games,
            connection,
            host: Box::new(host),
            asking: Arc::default(),
            timing: Timing::default(),
        }
    }

    pub fn enabled(&self) -> bool {
        self.saved.lock().unwrap().enabled
    }

    pub fn problem(&self) -> Option<String> {
        self.problem.lock().unwrap().clone()
    }

    pub fn switch_on(&self) -> Result<(), String> {
        let who = self.connection.identity().ok_or(NO_SERVER)?;
        let started = self.host.autostart_enabled();
        self.host.autostart(true).map_err(|_| NO_AUTOSTART)?;
        {
            let mut saved = self.saved.lock().unwrap();
            let mut next = saved.clone();
            if !next.enabled || next.server.as_ref() != Some(&who.server) {
                next = Saved {
                    enabled: true,
                    server: Some(who.server),
                    ..Saved::default()
                };
            }
            if write_json(&self.file, &next).is_err() {
                if !started {
                    let _ = self.host.autostart(false);
                }
                return Err(NOT_SAVED.into());
            }
            *saved = next;
        }
        self.switched.send_replace(());
        self.host.changed();
        Ok(())
    }

    /// Installations that are running go on as ones of this computer. Starting with the computer
    /// is a setting of the user and stays as it is.
    pub async fn switch_off(&self) {
        let who = self.connection.identity();
        let before = {
            let mut saved = self.saved.lock().unwrap();
            if !saved.enabled {
                return;
            }
            let before = std::mem::take(&mut *saved);
            // If it cannot be written, it is off until the next start at least.
            let _ = write_json(&self.file, &*saved);
            before
        };
        self.switched.send_replace(());
        *self.problem.lock().unwrap() = None;
        self.host.changed();
        if let Some(who) = who
            && who.session.is_some()
            && before.server.as_ref() == Some(&who.server)
        {
            let limit = Duration::from_secs(5);
            let sent = self
                .connection
                .send_as(&who, Method::DELETE, "/api/device", None, limit);
            let _ = sent.await;
        }
    }

    /// The user cancels the installation of this game here, so no order has a say in it anymore.
    /// To be called before the installation is cancelled.
    pub fn cancelled_here(&self, game: &str) {
        self.change(|saved| {
            saved.left.remove(game);
            saved.begun.retain(|order, g| {
                let keep = g != game;
                if !keep {
                    saved.stopped.insert(order.clone());
                }
                keep
            });
        });
    }

    /// Never returns.
    pub async fn run(&self) {
        let mut switched = self.switched.subscribe();
        let mut connected = self.connection.watch();
        let mut memory = Memory::default();
        loop {
            switched.borrow_and_update();
            connected.borrow_and_update();
            let who = self.connection.identity();
            let (enabled, agreed) = {
                let saved = self.saved.lock().unwrap();
                (saved.enabled, saved.server.clone())
            };
            // The user agreed for one server only.
            if enabled && who.as_ref().map(|w| &w.server) != agreed.as_ref() {
                self.switch_off().await;
                continue;
            }
            if !enabled {
                memory = Memory::default();
                self.set_problem(None);
            }
            match who.filter(|who| enabled && who.session.is_some()) {
                Some(who) => {
                    if memory.who.as_ref() != Some(&who) {
                        memory.forget_server();
                        memory.who = Some(who.clone());
                    }
                    tokio::select! {
                        biased;
                        _ = switched.changed() => {}
                        _ = connected.changed() => {}
                        _ = self.serve(&who, &mut memory) => {}
                    }
                }
                None => {
                    if enabled {
                        self.set_problem(Some(NOT_SIGNED_IN.into()));
                    }
                    tokio::select! {
                        _ = switched.changed() => {}
                        _ = connected.changed() => {}
                    }
                }
            }
        }
    }

    /// Works for one session, until it no longer counts.
    async fn serve(&self, who: &Identity, memory: &mut Memory) {
        let timing = self.timing;
        let mut registered: Option<Signature> = None;
        let mut register_at = Instant::now();
        let mut register_failures = 0;
        let mut seen: Option<String> = None;
        let mut poll: Option<Poll<'_>> = None;
        let mut poll_at = Instant::now();
        let mut started = Instant::now();
        let mut number = 0;
        let mut failures = 0;
        let mut tick = tokio::time::interval(timing.tick);
        tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        loop {
            if registered.as_ref().is_some_and(|r| *r != self.signature()) {
                register_at = register_at.min(Instant::now());
            }
            if Instant::now() >= register_at {
                let signature = self.signature();
                match self.register(who, &signature, memory).await {
                    Ok(()) => {
                        registered = Some(signature);
                        register_at = Instant::now() + timing.refresh;
                        register_failures = 0;
                        self.set_problem(None);
                    }
                    Err(Refused::Old) => {
                        registered = None;
                        register_at = Instant::now() + timing.old;
                        self.set_problem(Some(TOO_OLD.into()));
                    }
                    Err(Refused::SignedOut) => return self.wait_signed_out().await,
                    Err(Refused::Other(text)) => {
                        register_failures += 1;
                        register_at = Instant::now() + self.pause(register_failures);
                        self.set_problem(Some(text));
                    }
                }
            }
            self.work_through(who, memory).await;
            if poll.is_none() && registered.is_some() && Instant::now() >= poll_at {
                let mut path = "/api/device/orders".to_owned();
                if let Some(seen) = &seen {
                    let mut query = url::form_urlencoded::Serializer::new(String::new());
                    path = format!("{path}?{}", query.append_pair("seen", seen).finish());
                }
                memory.count += 1;
                number = memory.count;
                started = Instant::now();
                poll = Some(Box::pin(async move {
                    let limit = Duration::from_secs(40);
                    self.connection
                        .send_as(who, Method::GET, &path, None, limit)
                        .await
                }));
            }
            let answer = tokio::select! {
                answer = async { poll.as_mut().expect("guarded").await }, if poll.is_some() => answer,
                _ = self.wake.notified() => continue,
                _ = tick.tick() => continue,
            };
            poll = None;
            let list = match &answer {
                Some((200, text)) => serde_json::from_str::<List>(text)
                    .ok()
                    .filter(|list| list.orders.len() <= MOST_ORDERS),
                _ => None,
            };
            if let Some(list) = list {
                failures = 0;
                memory.reachable = true;
                self.set_problem(None);
                // A server that answers at once without news must not be asked without end.
                let idle = seen.as_ref() == Some(&list.revision) && started.elapsed() < timing.slow;
                poll_at = match idle {
                    true => Instant::now() + timing.slow,
                    false => started + timing.gap,
                };
                seen = Some(list.revision.clone());
                self.apply(list, number, memory).await;
                continue;
            }
            match answer {
                Some((404, _)) => {
                    registered = None;
                    register_at = Instant::now();
                    seen = None;
                    poll_at = Instant::now() + timing.slow;
                }
                Some((401, _)) => return self.wait_signed_out().await,
                answer => {
                    failures += 1;
                    memory.reachable = false;
                    poll_at = Instant::now() + self.pause(failures);
                    self.set_problem(Some(match answer {
                        Some((status, text)) if status != 200 => server_problem(status, &text),
                        _ => UNREACHABLE.into(),
                    }));
                }
            }
        }
    }

    /// Only a new session helps, and `run` notices that.
    async fn wait_signed_out(&self) {
        self.set_problem(Some(SIGNED_OUT.into()));
        std::future::pending().await
    }

    fn pause(&self, failures: u32) -> Duration {
        let doubled = self.timing.retry * (1 << (failures.clamp(1, 8) - 1));
        doubled.min(self.timing.longest)
    }

    fn signature(&self) -> Signature {
        let (folders, default) = self.games.folders();
        let mut games = self.games.installed();
        games.sort();
        Signature {
            folders,
            default,
            games,
        }
    }

    async fn register(
        &self,
        who: &Identity,
        signature: &Signature,
        memory: &mut Memory,
    ) -> Result<(), Refused> {
        let free = self.free_space(&signature.folders).await;
        let folders: Vec<Value> = (signature.folders.iter().zip(free))
            .map(|(path, free)| {
                let default = signature.default.as_ref() == Some(path);
                json!({ "path": path.to_string_lossy(), "free": free, "isDefault": default })
            })
            .collect();
        let body = json!({
            "name": computer_name(),
            "system": SYSTEM,
            "folders": folders,
            "games": signature.games,
        });
        let limit = Duration::from_secs(20);
        let answer = self
            .connection
            .send_as(who, Method::PUT, "/api/device", Some(&body), limit)
            .await;
        let (status, text) = answer.ok_or(Refused::Other(UNREACHABLE.into()))?;
        match status {
            200 => {
                let id = serde_json::from_str::<Value>(&text).ok();
                let id = id.and_then(|v| Some(v["id"].as_str()?.to_owned()));
                let id = id.ok_or(Refused::Old)?;
                if self.change(|saved| saved.adopt(&id)) {
                    memory.tracks.clear();
                    memory.orders.clear();
                }
                Ok(())
            }
            401 => Err(Refused::SignedOut),
            404 | 405 => Err(Refused::Old),
            _ => Err(Refused::Other(server_problem(status, &text))),
        }
    }

    /// Asks away from the async threads, as a network drive may take forever.
    async fn free_space(&self, folders: &[PathBuf]) -> Vec<Option<u64>> {
        let asked: Vec<_> = folders
            .iter()
            .map(|folder| {
                // One that still hangs is not asked a second time.
                if !self.asking.lock().unwrap().insert(folder.clone()) {
                    return None;
                }
                let (sender, receiver) = oneshot::channel();
                let (games, asking, folder) =
                    (self.games.clone(), self.asking.clone(), folder.clone());
                std::thread::spawn(move || {
                    let free = games.space_of(&folder);
                    asking.lock().unwrap().remove(&folder);
                    let _ = sender.send(free);
                });
                Some(receiver)
            })
            .collect();
        let end = tokio::time::Instant::now() + self.timing.space;
        let mut free = Vec::new();
        for receiver in asked {
            free.push(match receiver {
                Some(receiver) => tokio::time::timeout_at(end, receiver)
                    .await
                    .ok()
                    .and_then(Result::ok)
                    .flatten(),
                None => None,
            });
        }
        free
    }

    /// Takes in the answer to the poll with this number.
    async fn apply(&self, list: List, number: u64, memory: &mut Memory) {
        if !self.enabled() {
            return;
        }
        if self.change(|saved| saved.adopt(&list.device)) {
            memory.tracks.clear();
        }
        let orders: Vec<Order> = list
            .orders
            .into_iter()
            .filter(|o| valid_id(&o.id))
            .map(|mut order| {
                order.title = clean(&order.title);
                order
            })
            .collect();
        // Nothing is left to tell about an order that is gone.
        let listed = |id: &String| orders.iter().any(|o| o.id == *id);
        if !self.saved.lock().unwrap().stopped.iter().all(listed) {
            self.change(|saved| saved.stopped.retain(listed));
        }
        let cancelled = self.saved.lock().unwrap().cancelled(&orders);
        for (order, game) in cancelled {
            self.change(|saved| saved.begun.remove(&order));
            memory.tracks.remove(&order);
            self.cancel(game, memory).await;
        }
        memory.tracks.retain(|id, track| {
            match orders.iter().any(|o| o.id == *id) {
                // Asked after it was settled and still there: it was started anew.
                true => track.settled.is_none_or(|settled| number < settled),
                // The end is told even if the order left the list meanwhile.
                false => track.now.is_final() && track.settled.is_none(),
            }
        });
        memory.orders = orders;
    }

    /// Never an installed game, and so never an update.
    async fn cancel(&self, game: String, memory: &mut Memory) {
        let job = self.games.progress(&game);
        if job.is_none() || self.games.installed().contains(&game) {
            return;
        }
        memory.cancelling.insert(game.clone());
        let games = self.games.clone();
        // It removes the files of a failed one right away.
        let _ = tokio::task::spawn_blocking(move || games.cancel(&game)).await;
    }

    /// Takes new orders, looks how the others are doing, and tells the server.
    async fn work_through(&self, who: &Identity, memory: &mut Memory) {
        if !self.enabled() {
            return;
        }
        (memory.cancelling).retain(|game| self.games.progress(game).is_some());
        self.forget_left();
        for order in memory.orders.clone() {
            if !memory.tracks.contains_key(&order.id) {
                self.take(order, memory);
            }
        }
        let ids: Vec<String> = memory.tracks.keys().cloned().collect();
        for id in ids {
            self.observe(&id, memory);
            self.report(who, &id, memory).await;
        }
    }

    /// Without a job there is no unfinished installation, and a later one is the user's.
    fn forget_left(&self) {
        let open = |game: &String| self.games.progress(game).is_some();
        let all_open = self.saved.lock().unwrap().left.iter().all(open);
        if !all_open {
            self.change(|saved| saved.left.retain(open));
        }
    }

    fn take(&self, order: Order, memory: &mut Memory) {
        let game = &order.game_id;
        // Read in this order, as an installation is noted before its job ends.
        let job = self.games.progress(game);
        let installed = self.games.installed().contains(game);
        // The one that is stopping belongs to an order that is gone.
        if memory.cancelling.contains(game) && job.is_some() {
            return;
        }
        let (begun, stopped) = {
            let saved = self.saved.lock().unwrap();
            let begun = saved.begun.contains_key(&order.id);
            (begun, saved.stopped.contains(&order.id))
        };
        let mut track = Track::new(order);
        match job {
            _ if installed => self.finish(&mut track, Report::new("done"), memory),
            _ if stopped => self.fail(&mut track, CANCELLED_HERE.into(), memory),
            Some(job) if job.status != Status::Failed => {}
            // Its end is still to be told.
            None if begun => self.fail(&mut track, CANCELLED_HERE.into(), memory),
            _ => self.begin(&mut track, memory),
        }
        memory.tracks.insert(track.order.id.clone(), track);
    }

    fn begin(&self, track: &mut Track, memory: &mut Memory) {
        let order = track.order.clone();
        let game = &order.game_id;
        // What the user started here is never cancelled by the web.
        let ours =
            self.games.progress(game).is_none() || self.saved.lock().unwrap().began(&order.game_id);
        let folder = order.folder.as_ref().map(PathBuf::from);
        if let Err(text) = self.games.prepare(game, &order.title, None, folder) {
            return self.fail(track, text, memory);
        }
        let mut announce = false;
        self.change(|saved| {
            if ours {
                saved.left.remove(game);
                saved.begun.retain(|_, g| g != game);
                saved.begun.insert(order.id.clone(), game.clone());
            }
            if !saved.announced.contains(&order.id) {
                saved.announced.push(order.id.clone());
                let extra = saved.announced.len().saturating_sub(REMEMBERED);
                saved.announced.drain(..extra);
                announce = true;
            }
        });
        let (games, connection, game) = (self.games.clone(), self.connection.clone(), game.clone());
        tokio::spawn(async move { games.install(&connection, &game).await });
        self.host.games_changed();
        if announce {
            self.host.notify(&order.title, INSTALLING);
        }
        track.again = None;
    }

    fn observe(&self, id: &str, memory: &mut Memory) {
        let Some(mut track) = memory.tracks.remove(id) else {
            return;
        };
        if !track.now.is_final() {
            let game = &track.order.game_id;
            let job = self.games.progress(game);
            if self.games.installed().contains(game) {
                let total = track.now.total;
                let done = Report {
                    done: total,
                    total,
                    ..Report::new("done")
                };
                self.finish(&mut track, done, memory);
            } else if self.saved.lock().unwrap().stopped.contains(id) {
                // A job that is there now was started by hand.
                self.fail(&mut track, CANCELLED_HERE.into(), memory);
            } else if let Some(job) = job {
                let error = job.error.unwrap_or_default();
                match job.status {
                    // The server was lost, which is no reason to give up.
                    Status::Failed if error == UNREACHABLE || error == SIGNED_OUT => {
                        track.now.state = "waiting";
                        match track.again {
                            None => {
                                let pause = self.timing.lost * (1 << track.lost.min(5));
                                track.again = Some(Instant::now() + pause);
                                track.lost += 1;
                            }
                            Some(again) if memory.reachable && Instant::now() >= again => {
                                self.begin(&mut track, memory);
                            }
                            Some(_) => {}
                        }
                    }
                    Status::Failed => self.fail(&mut track, error, memory),
                    status => {
                        if status == Status::Loading && job.done > track.furthest {
                            track.furthest = job.done;
                            track.lost = 0;
                        }
                        track.now = Report {
                            done: job.done,
                            total: job.total,
                            ..Report::new(match status {
                                Status::Loading if job.paused => "waiting",
                                Status::Loading => "loading",
                                Status::Unpacking | Status::Applying => "unpacking",
                                _ => "waiting",
                            })
                        };
                    }
                }
            } else {
                self.fail(&mut track, CANCELLED_HERE.into(), memory);
            }
        }
        memory.tracks.insert(id.into(), track);
    }

    fn finish(&self, track: &mut Track, end: Report, memory: &mut Memory) {
        let (order, game) = (&track.order.id, &track.order.game_id);
        self.change(|saved| {
            saved.begun.remove(order);
            saved.left.remove(game);
        });
        self.announce(&track.order, "done", INSTALLED, memory);
        track.now = end;
    }

    fn fail(&self, track: &mut Track, error: String, memory: &mut Memory) {
        let (order, game) = (&track.order.id, &track.order.game_id);
        let job = self.games.progress(game).is_some();
        if job {
            self.change(|saved| {
                if let Some(game) = saved.begun.remove(order) {
                    saved.left.insert(game);
                }
            });
        } else if error == CANCELLED_HERE {
            // Noted until the server knows, so that it is not begun again.
            self.change(|saved| {
                saved.begun.remove(order);
                saved.stopped.insert(order.clone());
            });
        }
        self.announce(&track.order, "failed", FAILED, memory);
        track.now = Report {
            error: Some(error),
            ..Report::new("failed")
        };
    }

    fn announce(&self, order: &Order, kind: &'static str, body: &str, memory: &mut Memory) {
        if memory.said.insert((order.id.clone(), kind)) {
            self.host.notify(&order.title, body);
        }
    }

    async fn report(&self, who: &Identity, id: &str, memory: &mut Memory) {
        let Some(track) = memory.tracks.get_mut(id) else {
            return;
        };
        if track.settled.is_some()
            || Instant::now() < track.not_before
            || !track.now.is_due(track.sent.as_ref(), self.timing.progress)
        {
            return;
        }
        let report = track.now.clone();
        let path = format!("/api/device/orders/{id}");
        let body = json!(report);
        let limit = Duration::from_secs(10);
        let answer = self
            .connection
            .send_as(who, Method::PUT, &path, Some(&body), limit)
            .await;
        match answer.map(|(status, _)| status) {
            Some(status @ (200 | 204 | 404)) => {
                let last = report.is_final();
                // A 404 for progress leaves it to the next list whether to cancel.
                if last {
                    self.change(|saved| {
                        saved.begun.remove(id);
                        saved.stopped.remove(id);
                    });
                }
                if last || status == 404 {
                    memory.count += 1;
                    track.settled = Some(memory.count);
                }
                track.sent = Some((report, Instant::now()));
                track.failures = 0;
            }
            _ => {
                track.failures += 1;
                track.not_before = Instant::now() + self.pause(track.failures);
            }
        }
    }

    /// Changes what is saved, as long as the switch is on.
    fn change<T: Default>(&self, change: impl FnOnce(&mut Saved) -> T) -> T {
        let mut saved = self.saved.lock().unwrap();
        if !saved.enabled {
            return T::default();
        }
        let result = change(&mut saved);
        // If it cannot be written, it still counts while the app runs.
        let _ = write_json(&self.file, &*saved);
        result
    }

    fn set_problem(&self, text: Option<String>) {
        {
            let mut problem = self.problem.lock().unwrap();
            if *problem == text {
                return;
            }
            *problem = text;
        }
        self.host.changed();
    }
}

/// A title of an order as it may be saved and shown.
fn clean(title: &str) -> String {
    (title.chars().filter(|c| !c.is_control()))
        .take(LONGEST_TITLE)
        .collect()
}

fn computer_name() -> String {
    #[cfg(windows)]
    let name = std::env::var("COMPUTERNAME").ok();
    #[cfg(unix)]
    let name = fs::read_to_string("/etc/hostname")
        .ok()
        .filter(|name| !name.trim().is_empty())
        .or_else(host_name);
    match name.map(|name| name.trim().to_owned()) {
        Some(name) if !name.is_empty() => name,
        _ => "PC".into(),
    }
}

#[cfg(unix)]
fn host_name() -> Option<String> {
    let mut buffer = [0u8; 256];
    // SAFETY: the length given is that of the buffer.
    let failed = unsafe { libc::gethostname(buffer.as_mut_ptr().cast(), buffer.len()) };
    let length = buffer.iter().position(|c| *c == 0)?;
    (failed == 0).then(|| String::from_utf8_lossy(&buffer[..length]).into_owned())
}

#[cfg(test)]
#[path = "orders_tests.rs"]
mod tests;
