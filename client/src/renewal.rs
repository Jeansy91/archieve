//! Keeps the client itself up to date with the installer its server offers. Nothing is run
//! that is not signed with the key of this build, and never while something would be cut off.

use std::{
    fs,
    io::{self, Read, Write},
    path::{Path, PathBuf},
    process::{Command, Stdio},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicUsize, Ordering},
    },
    time::{Duration, Instant},
};

use minisign_verify::{PublicKey, Signature};
use reqwest::Method;
use serde::{Deserialize, Serialize};
use tokio::sync::Notify;

use crate::{
    connection::{Connection, write_json},
    downloads::Downloads,
};

/// Which build this is, as counted by the commits. Without it, as when built by oneself,
/// the client never updates itself.
pub const BUILD: Option<u64> = match option_env!("ARCHIEVE_BUILD") {
    Some(text) => number(text),
    None => None,
};

const KEY: &str = include_str!("../update.pub");
const VERSION: &str = env!("CARGO_PKG_VERSION");
/// No installer is larger, whatever a server says.
const LARGEST: u64 = 300 << 20;
/// So often a build is tried without being asked.
const MOST_ATTEMPTS: u32 = 3;
const LONGEST_VERSION: usize = 32;
const ATTEMPTS: &str = "attempts.json";

const NOT_APPLIED: &str = "Die neue Version ließ sich nicht einspielen. Lade den Client auf der Seite deines Servers neu herunter und installiere ihn darüber.";
const NOTHING_READY: &str = "Es ist keine neue Version bereit.";
const DAMAGED: &str = "Die neue Version ist beschädigt. Archieve lädt sie noch einmal.";
const NOT_STARTED: &str = "Die neue Version ließ sich nicht starten.";
const DOWNLOADING: &str = "Es wird noch eine Datei heruntergeladen. Warte, bis das fertig ist, und versuche es dann noch einmal.";
const PLAYING: &str =
    "Es läuft noch Musik oder ein Video. Halte die Wiedergabe an und versuche es dann noch einmal.";

/// A positive number, and nothing else.
const fn number(text: &str) -> Option<u64> {
    let bytes = text.as_bytes();
    let (mut value, mut at) = (0u64, 0);
    while at < bytes.len() {
        if !bytes[at].is_ascii_digit() {
            return None;
        }
        let Some(tens) = value.checked_mul(10) else {
            return None;
        };
        let Some(next) = tens.checked_add((bytes[at] - b'0') as u64) else {
            return None;
        };
        value = next;
        at += 1;
    }
    if value == 0 { None } else { Some(value) }
}

/// What installers for this computer are made for.
pub fn target() -> String {
    format!("{}-{}", std::env::consts::OS, std::env::consts::ARCH)
}

/// What the updating needs from the app around it.
pub trait Host: Send + Sync + 'static {
    /// Whether the window is hidden and Archieve waits next to the clock.
    fn hidden(&self) -> bool;
    /// What a restart would cut off among the games, in words for the user.
    fn occupied(&self) -> Option<&'static str>;
    /// What `status` shows has changed.
    fn changed(&self);
    /// Ends the app, so that the installer can replace it.
    fn quit(&self);
}

#[derive(Clone, Copy)]
struct Timing {
    /// Before the first look.
    start: Duration,
    /// Between two looks.
    hour: Duration,
    /// The first pause after the server did not answer, and the longest.
    later: Duration,
    later_longest: Duration,
    /// The same after an installer that is not right.
    bad: Duration,
    bad_longest: Duration,
    /// How often it is looked whether the moment for installing has come.
    tick: Duration,
    /// How long the window has to be hidden with nothing going on.
    hidden: Duration,
}

impl Default for Timing {
    fn default() -> Self {
        let seconds = Duration::from_secs;
        Self {
            start: seconds(10),
            hour: seconds(3600),
            later: seconds(60),
            later_longest: seconds(3600),
            bad: seconds(300),
            bad_longest: seconds(24 * 3600),
            tick: seconds(15),
            hidden: seconds(300),
        }
    }
}

#[derive(Clone, Copy, PartialEq, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum State {
    Off,
    /// No server has said yet whether there is something newer.
    Unknown,
    Current,
    Loading,
    Ready,
    Failed,
}

/// What the window shows.
#[derive(Clone, PartialEq, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Status {
    version: &'static str,
    build: Option<u64>,
    state: State,
    next: Option<String>,
    next_build: Option<u64>,
    problem: Option<&'static str>,
}

/// The occasions to run an installer.
#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Occasion {
    /// Before the window shows, `hidden` if Archieve came up with the computer.
    Start { hidden: bool },
    /// The user quits Archieve.
    Exit,
    /// Archieve waits next to the clock.
    Background,
    /// The user asked for it.
    Button,
}

impl Occasion {
    /// The installers of Tauri understand these. "/ARGS" has to be the last one.
    fn arguments(self) -> &'static [&'static str] {
        match self {
            Self::Start { hidden: false } | Self::Button => &["/P", "/R", "/UPDATE"],
            Self::Start { hidden: true } | Self::Background => {
                &["/S", "/R", "/UPDATE", "/ARGS", crate::shell::HIDDEN]
            }
            Self::Exit => &["/S", "/UPDATE"],
        }
    }
}

/// The signed words about an installer.
#[derive(Debug, PartialEq)]
struct Comment {
    target: String,
    version: String,
    build: u64,
}

impl Comment {
    /// Exactly "archieve-client target:… version:… build:…".
    fn parse(text: &str) -> Option<Self> {
        let mut words = text.split(' ');
        if words.next()? != "archieve-client" {
            return None;
        }
        let target = words.next()?.strip_prefix("target:")?;
        let version = words.next()?.strip_prefix("version:")?;
        let build = number(words.next()?.strip_prefix("build:")?)?;
        // The version is shown to the user.
        let harmless = |c: char| c.is_ascii_alphanumeric() || ".-+".contains(c);
        if words.next().is_some()
            || version.is_empty()
            || version.len() > LONGEST_VERSION
            || !version.chars().all(harmless)
        {
            return None;
        }
        Some(Self {
            target: target.into(),
            version: version.into(),
            build,
        })
    }
}

#[derive(Deserialize)]
struct Offer {
    installer: Option<Offered>,
    signature: Option<String>,
}

#[derive(Deserialize)]
struct Offered {
    size: u64,
}

#[derive(Clone, Copy, Serialize, Deserialize)]
struct Attempts {
    build: u64,
    count: u32,
}

#[derive(Clone)]
struct Ready {
    build: u64,
    version: String,
}

#[derive(Default)]
struct Inner {
    /// A server said that there is nothing newer.
    answered: bool,
    loading: bool,
    ready: Option<Ready>,
}

/// How a look at the server went.
#[derive(Clone, Copy, PartialEq, Debug)]
enum Outcome {
    /// Nothing more to do for now, also without a session or with an older server.
    Settled,
    /// The server did not answer.
    Later,
    /// What the server offers is not right, or cannot be kept.
    Bad,
}

pub struct Renewal {
    folder: PathBuf,
    /// None if this client never updates itself. Then nothing is loaded or removed.
    build: Option<u64>,
    key: PublicKey,
    target: String,
    connection: Arc<Connection>,
    /// The limit of the user and the pause during games, for loading an installer.
    allowance: Arc<Downloads>,
    host: Box<dyn Host>,
    inner: Mutex<Inner>,
    /// Whether an installer was started. Held while one is, so that never two are.
    launched: Mutex<bool>,
    playing: AtomicBool,
    downloads: AtomicUsize,
    /// Woken when the server should be asked again.
    again: Notify,
    timing: Timing,
}

/// A file that is being saved for the user.
pub struct Downloading(Arc<Renewal>);

impl Drop for Downloading {
    fn drop(&mut self) {
        self.0.downloads.fetch_sub(1, Ordering::Relaxed);
    }
}

impl Renewal {
    pub fn load(
        folder: PathBuf,
        build: Option<u64>,
        connection: Arc<Connection>,
        allowance: Arc<Downloads>,
        host: impl Host,
    ) -> Self {
        // A test makes sure of it, so a build with a broken key never gets out.
        let key = PublicKey::decode(KEY).expect("update.pub is a key of minisign");
        let host = Box::new(host);
        Self::with_key(folder, build, key, target(), connection, allowance, host)
    }

    fn with_key(
        folder: PathBuf,
        build: Option<u64>,
        key: PublicKey,
        target: String,
        connection: Arc<Connection>,
        allowance: Arc<Downloads>,
        host: Box<dyn Host>,
    ) -> Self {
        let renewal = Self {
            folder,
            build,
            key,
            target,
            connection,
            allowance,
            host,
            inner: Mutex::default(),
            launched: Mutex::new(false),
            playing: AtomicBool::new(false),
            downloads: AtomicUsize::new(0),
            again: Notify::new(),
            timing: Timing::default(),
        };
        renewal.restore();
        renewal
    }

    /// Picks up what an earlier run has loaded, and removes what is used up.
    fn restore(&self) {
        let Some(own) = self.build else { return };
        if self
            .attempts()
            .is_ok_and(|a| a.is_some_and(|a| a.build <= own))
        {
            let _ = fs::remove_file(self.folder.join(ATTEMPTS));
        }
        let mut builds: Vec<u64> = fs::read_dir(&self.folder)
            .into_iter()
            .flatten()
            .filter_map(|entry| {
                let name = entry.ok()?.file_name();
                number(name.to_str()?.strip_suffix(".exe")?)
            })
            .filter(|build| *build > own)
            .collect();
        builds.sort_unstable();
        let ready = builds
            .into_iter()
            .rev()
            .find_map(|build| self.verified(build));
        self.tidy(ready.as_ref().map(|r| r.build));
        self.inner.lock().unwrap().ready = ready;
    }

    fn installer(&self, build: u64) -> PathBuf {
        self.folder.join(format!("{build}.exe"))
    }

    fn signature_file(&self, build: u64) -> PathBuf {
        self.folder.join(format!("{build}.minisig"))
    }

    /// Removes everything but the installer of `keep`.
    fn tidy(&self, keep: Option<u64>) {
        let keep = keep.map(|build| [self.installer(build), self.signature_file(build)]);
        for entry in fs::read_dir(&self.folder).into_iter().flatten().flatten() {
            let path = entry.path();
            let ours = path
                .extension()
                .is_some_and(|e| e == "exe" || e == "minisig" || e == "part");
            if ours && !keep.as_ref().is_some_and(|k| k.contains(&path)) {
                // An installer that still runs cannot be removed, which the next look does.
                let _ = fs::remove_file(path);
            }
        }
    }

    /// Whether `file` is what was signed, and what the signature says about it. Accepts only
    /// newer installers for this computer.
    fn check_file(&self, file: &Path, signature: &str) -> Option<Comment> {
        let signature = Signature::decode(signature).ok()?;
        // Refuses the old kind of signatures, and those of other keys.
        let mut verifier = self.key.verify_stream(&signature).ok()?;
        let mut file = fs::File::open(file).ok()?;
        let mut buffer = vec![0; 64 * 1024];
        loop {
            match file.read(&mut buffer) {
                Ok(0) => break,
                Ok(length) => verifier.update(&buffer[..length]),
                Err(e) if e.kind() == io::ErrorKind::Interrupted => {}
                Err(_) => return None,
            }
        }
        // Covers the file and the trusted comment.
        verifier.finalize().ok()?;
        let comment = Comment::parse(signature.trusted_comment())?;
        (comment.target == self.target && comment.build > self.build?).then_some(comment)
    }

    /// The installer of this build, if it is still as it was signed.
    fn verified(&self, build: u64) -> Option<Ready> {
        let signature = fs::read_to_string(self.signature_file(build)).ok()?;
        let comment = self.check_file(&self.installer(build), &signature)?;
        (comment.build == build).then_some(Ready {
            build,
            version: comment.version,
        })
    }

    /// None if nothing was tried yet. Fails if that cannot be told.
    fn attempts(&self) -> io::Result<Option<Attempts>> {
        match fs::read(self.folder.join(ATTEMPTS)) {
            // A damaged file is written anew by the next attempt.
            Ok(bytes) => Ok(serde_json::from_slice(&bytes).ok()),
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
            Err(e) => Err(e),
        }
    }

    fn tried(&self, build: u64) -> u32 {
        match self.attempts() {
            Ok(Some(a)) if a.build == build => a.count,
            Ok(_) => 0,
            Err(_) => MOST_ATTEMPTS,
        }
    }

    /// Notes an attempt before it happens. False if there must be none.
    fn count(&self, build: u64) -> bool {
        let count = self.tried(build);
        count < MOST_ATTEMPTS
            && write_json(
                &self.folder.join(ATTEMPTS),
                &Attempts {
                    build,
                    count: count + 1,
                },
            )
            .is_ok()
    }

    pub fn status(&self) -> Status {
        let inner = self.inner.lock().unwrap();
        let ready = inner.ready.as_ref();
        let state = match ready {
            _ if self.build.is_none() => State::Off,
            Some(ready) if self.tried(ready.build) >= MOST_ATTEMPTS => State::Failed,
            Some(_) => State::Ready,
            None if inner.loading => State::Loading,
            None if inner.answered => State::Current,
            None => State::Unknown,
        };
        Status {
            version: VERSION,
            build: self.build,
            state,
            next: ready.map(|r| r.version.clone()),
            next_build: ready.map(|r| r.build),
            problem: (state == State::Failed).then_some(NOT_APPLIED),
        }
    }

    fn set(&self, change: impl FnOnce(&mut Inner)) {
        let before = self.status();
        change(&mut self.inner.lock().unwrap());
        if self.status() != before {
            self.host.changed();
        }
    }

    fn ready(&self) -> Option<Ready> {
        self.inner.lock().unwrap().ready.clone()
    }

    /// Runs the installer that is ready. The app has to end right after, which is up to the
    /// caller. False if there was nothing to do.
    fn apply(&self, occasion: Occasion) -> Result<bool, &'static str> {
        let mut launched = self.launched.lock().unwrap();
        if *launched {
            return Ok(false);
        }
        let Some(ready) = self.ready() else {
            return Err(NOTHING_READY);
        };
        let automatic = occasion != Occasion::Button;
        if automatic && self.tried(ready.build) >= MOST_ATTEMPTS {
            return Ok(false);
        }
        // Checked again right before it runs.
        if self.verified(ready.build).is_none() {
            self.tidy(None);
            self.set(|inner| inner.ready = None);
            self.again.notify_one();
            return Err(DAMAGED);
        }
        // Without the note, a broken installer could be started for ever.
        if automatic {
            let counted = self.count(ready.build);
            self.host.changed();
            if !counted {
                return Ok(false);
            }
        }
        launch(&self.installer(ready.build), occasion.arguments()).map_err(|_| NOT_STARTED)?;
        *launched = true;
        Ok(true)
    }

    /// Whether the app has to end now, before it shows anything.
    pub fn apply_at_start(&self, hidden: bool) -> bool {
        self.apply(Occasion::Start { hidden }) == Ok(true)
    }

    /// The app is ending anyway. Does nothing if an installer is why it ends.
    pub fn apply_on_exit(&self) {
        let _ = self.apply(Occasion::Exit);
    }

    /// On the button of the user.
    pub fn apply_now(&self) -> Result<(), String> {
        if let Some(problem) = self.occupied() {
            return Err(problem.into());
        }
        if self.apply(Occasion::Button)? {
            self.host.quit();
        }
        Ok(())
    }

    /// What a restart would cut off.
    fn occupied(&self) -> Option<&'static str> {
        self.host
            .occupied()
            .or_else(|| (self.downloads.load(Ordering::Relaxed) > 0).then_some(DOWNLOADING))
            .or_else(|| self.playing.load(Ordering::Relaxed).then_some(PLAYING))
    }

    /// Whether the window plays music or a video.
    pub fn set_playing(&self, playing: bool) {
        self.playing.store(playing, Ordering::Relaxed);
    }

    /// Counts as going on until the result is dropped.
    pub fn downloading(self: &Arc<Self>) -> Downloading {
        self.downloads.fetch_add(1, Ordering::Relaxed);
        Downloading(self.clone())
    }

    pub async fn run(self: Arc<Self>) {
        if self.build.is_none() {
            return;
        }
        let waiting = self.clone();
        let waiting = tokio::spawn(async move { waiting.wait_for_quiet().await });
        self.follow_server().await;
        waiting.abort();
    }

    /// Installs once the window was hidden and nothing went on for long enough.
    async fn wait_for_quiet(self: Arc<Self>) {
        let mut since = None;
        loop {
            tokio::time::sleep(self.timing.tick).await;
            if self.ready().is_none() || !self.host.hidden() || self.occupied().is_some() {
                since = None;
                continue;
            }
            if since.get_or_insert_with(Instant::now).elapsed() < self.timing.hidden {
                continue;
            }
            let renewal = self.clone();
            let applied =
                tokio::task::spawn_blocking(move || renewal.apply(Occasion::Background)).await;
            if matches!(applied, Ok(Ok(true))) {
                self.host.quit();
                return;
            }
            since = None;
        }
    }

    /// The server, and whether someone is signed in there.
    fn who(&self) -> Option<(String, bool)> {
        let identity = self.connection.identity()?;
        Some((identity.server, identity.session.is_some()))
    }

    async fn follow_server(&self) {
        let mut connected = self.connection.watch();
        let mut who = self.who();
        let mut failures = 0u32;
        let mut pause = self.timing.start;
        loop {
            let wait = tokio::time::sleep(pause);
            tokio::pin!(wait);
            loop {
                tokio::select! {
                    _ = &mut wait => break,
                    _ = self.again.notified() => break,
                    Ok(()) = connected.changed() => {
                        // Only another server or signing in or out counts, not each new
                        // session, which would cut the pauses short.
                        let now = self.who();
                        if now != who {
                            if now.as_ref().map(|w| &w.0) != who.as_ref().map(|w| &w.0) {
                                self.set(|inner| inner.answered = false);
                            }
                            who = now;
                            failures = 0;
                            break;
                        }
                    }
                }
            }
            let grown = |first: Duration, longest: Duration| {
                first.saturating_mul(1 << failures.min(16)).min(longest)
            };
            let timing = self.timing;
            self.allowance.resumed().await;
            pause = match self.check().await {
                Outcome::Settled => {
                    failures = 0;
                    timing.hour
                }
                outcome => {
                    let pause = match outcome {
                        Outcome::Later => grown(timing.later, timing.later_longest),
                        _ => grown(timing.bad, timing.bad_longest),
                    };
                    failures = failures.saturating_add(1);
                    pause
                }
            };
        }
    }

    /// Asks the server once, and loads what is newer.
    async fn check(&self) -> Outcome {
        let Some(own) = self.build else {
            return Outcome::Settled;
        };
        let ready = self.ready().map(|r| r.build);
        self.tidy(ready);
        let Some(who) = self.connection.identity().filter(|w| w.session.is_some()) else {
            return Outcome::Settled;
        };
        let limit = Duration::from_secs(30);
        let answer = self
            .connection
            .send_as(&who, Method::GET, "/api/client", None, limit)
            .await;
        let text = match answer {
            Some((200, text)) => text,
            Some((status, _)) if status < 500 => return Outcome::Settled,
            _ => return Outcome::Later,
        };
        // An older server sends no signature.
        let Ok(Offer {
            installer: Some(installer),
            signature: Some(signature),
        }) = serde_json::from_str(&text)
        else {
            return Outcome::Settled;
        };
        let Ok(decoded) = Signature::decode(&signature) else {
            return Outcome::Bad;
        };
        // Not yet checked, which is only possible with the file. It decides what is loaded.
        let Some(comment) = Comment::parse(decoded.trusted_comment()) else {
            return Outcome::Bad;
        };
        if comment.target != self.target {
            return Outcome::Settled;
        }
        if comment.build <= own {
            self.set(|inner| inner.answered = true);
            return Outcome::Settled;
        }
        if ready.is_some_and(|ready| ready >= comment.build) {
            return Outcome::Settled;
        }
        // Nothing is loaded that could never pass.
        if self.key.verify_stream(&decoded).is_err()
            || installer.size == 0
            || installer.size > LARGEST
        {
            self.set(|inner| inner.answered = false);
            return Outcome::Bad;
        }
        self.set(|inner| {
            inner.answered = false;
            inner.loading = true;
        });
        let loaded = self.fetch(comment.build, installer.size, &signature).await;
        if loaded.is_err() {
            let _ = fs::remove_file(self.folder.join(format!("{}.part", comment.build)));
        }
        self.set(|inner| {
            inner.loading = false;
            if let Ok(ready) = &loaded {
                inner.ready = Some(ready.clone());
            }
        });
        match loaded {
            Ok(ready) => {
                self.tidy(Some(ready.build));
                Outcome::Settled
            }
            Err(outcome) => outcome,
        }
    }

    /// Loads the installer and gives it its name only once the signature is right.
    async fn fetch(&self, build: u64, size: u64, signature: &str) -> Result<Ready, Outcome> {
        let part = self.folder.join(format!("{build}.part"));
        let mut response = self
            .connection
            .file("/api/client/installer", 0, "", false)
            .await
            .map_err(|_| Outcome::Later)?;
        let mut file = fs::create_dir_all(&self.folder)
            .and_then(|_| fs::File::create(&part))
            .map_err(|_| Outcome::Bad)?;
        let mut done = 0u64;
        loop {
            self.allowance.resumed().await;
            let Some(chunk) = response.chunk().await.map_err(|_| Outcome::Later)? else {
                break;
            };
            done += chunk.len() as u64;
            if done > size {
                return Err(Outcome::Bad);
            }
            file.write_all(&chunk).map_err(|_| Outcome::Bad)?;
            self.allowance.spend(chunk.len()).await;
        }
        file.sync_all().map_err(|_| Outcome::Bad)?;
        drop(file);
        if done != size {
            return Err(Outcome::Bad);
        }
        let comment = self
            .check_file(&part, signature)
            .filter(|c| c.build == build)
            .ok_or(Outcome::Bad)?;
        // The signature first, so that an installer under its name is always complete.
        fs::write(self.signature_file(build), signature)
            .and_then(|_| fs::rename(&part, self.installer(build)))
            .map_err(|_| Outcome::Bad)?;
        Ok(Ready {
            build,
            version: comment.version,
        })
    }
}

/// Starts the installer and leaves it running on its own. It needs no administrator.
fn launch(installer: &Path, arguments: &[&str]) -> io::Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(installer, fs::Permissions::from_mode(0o700))?;
    }
    let mut command = Command::new(installer);
    command
        .args(arguments)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    let mut tries = 0;
    loop {
        match command.spawn() {
            // On unix, a process that was just forked may still hold the file open.
            Err(e) if e.kind() == io::ErrorKind::ExecutableFileBusy && tries < 20 => {
                tries += 1;
                std::thread::sleep(Duration::from_millis(25));
            }
            result => return result.map(drop),
        }
    }
}

#[cfg(test)]
#[path = "renewal_tests.rs"]
mod tests;
