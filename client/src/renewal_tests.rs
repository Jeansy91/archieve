use std::sync::atomic::AtomicU32;

use super::*;
use crate::connection::tests::serve;

// A key that only exists for these tests, and what minisign signed with it.
const PUBLIC: &str = "RWQPRq/Hl+Fhy4LVUAOXoOlfcWfi09VZBWEBg/r7j9VOL5UQL8TYL+7m";
/// Stands for an installer, and writes down how it was run.
const INSTALLER: &[u8] = b"#!/bin/sh\necho \"$@\" > \"$0.args\"\n";
/// "target:windows-x86_64 version:0.1.0 build:412"
const SIGNED: &str = "untrusted comment: signature from minisign secret key
RUQPRq/Hl+Fhy5P2PYMub8oFtrCUz2pTA9REt8npzbFOzUIQDtOzGvOAq/onMIafR5OtttBzUTKgDj8LnuiHQ0UwyfwR1Q41mwE=
trusted comment: archieve-client target:windows-x86_64 version:0.1.0 build:412
G9mZvfW0IpVAgiDhAC01xuWJoblknDaciCiHH6p6u4EXrA3rVaz/KivmfwlszZIk5Gkti4aoP0XIJmngU0q6Aw==
";
/// "version:0.2.0 build:413"
const NEWER: &str = "untrusted comment: signature from minisign secret key
RUQPRq/Hl+Fhy5P2PYMub8oFtrCUz2pTA9REt8npzbFOzUIQDtOzGvOAq/onMIafR5OtttBzUTKgDj8LnuiHQ0UwyfwR1Q41mwE=
trusted comment: archieve-client target:windows-x86_64 version:0.2.0 build:413
PqiCdxoLiETCQKdGcyFNQnWTDO12EGjFBgWyjJOG20ngFQH52X7kGHykidM1Vi+/L2L4W4/rtL+0sezz++BEBA==
";
/// "target:linux-x86_64 version:0.1.0 build:412"
const OTHER_TARGET: &str = "untrusted comment: signature from minisign secret key
RUQPRq/Hl+Fhy5P2PYMub8oFtrCUz2pTA9REt8npzbFOzUIQDtOzGvOAq/onMIafR5OtttBzUTKgDj8LnuiHQ0UwyfwR1Q41mwE=
trusted comment: archieve-client target:linux-x86_64 version:0.1.0 build:412
nRsZrcsGk1UHHOPFQy7eAJxp+/BteBmxmeHbOquPkpKspCAdHfngLPwGKX3yPw7fRQg4k2zPpAbMU7u5lPl2DA==
";
/// Signed without hashing first, as minisign did before 0.11.
const LEGACY: &str = "untrusted comment: signature from minisign secret key
RWQPRq/Hl+Fhy/nHycuQ67GS9nVpOHWxRHHpIZRY7PfSb3Kr2cbce+T7JsjBl+DmcFfrb3KCYlZb6O00PZgZK1Qf+W5/MIHLNgI=
trusted comment: archieve-client target:windows-x86_64 version:0.1.0 build:412
MfkcX2IHBurbYXuRxvoArwwWmG0SFGcsL4NtTrliGEqMuVRxd3ccmxkATuXbwtufMPqUJ7/4RlKv+oWSGNPcAA==
";
/// Signed with another key.
const FOREIGN: &str = "untrusted comment: signature from minisign secret key
RUQlB0dQ277iFUBmGY8eIR+9En9gkB5af24THtoVwP29ciIjdmJeM8j/7Drpd8imYW/M6seoU1h6zTFTbDQvJLKZB0uYCiRiDwc=
trusted comment: archieve-client target:windows-x86_64 version:0.1.0 build:412
fV3J33hrXoJOMjIbHqmyNIJfmhfZQXXbFG26Ron+GCkefpVl2FnbtlRTAUWjvJfl+yVSM1vIcWJGbH12liYxDg==
";

/// What the server offers, and what was asked of it.
struct Server {
    status: u16,
    /// The size it names. None for the true one.
    size: Option<u64>,
    signature: Option<String>,
    installer: Vec<u8>,
    loads: usize,
    asked: usize,
}

#[derive(Default)]
struct Seen {
    hidden: AtomicBool,
    occupied: AtomicBool,
    changes: AtomicU32,
    quits: AtomicU32,
}

struct Fake(Arc<Seen>);

impl Host for Fake {
    fn hidden(&self) -> bool {
        self.0.hidden.load(Ordering::Relaxed)
    }

    fn occupied(&self) -> Option<&'static str> {
        self.0.occupied.load(Ordering::Relaxed).then_some("Spiel")
    }

    fn changed(&self) {
        self.0.changes.fetch_add(1, Ordering::Relaxed);
    }

    fn quit(&self) {
        self.0.quits.fetch_add(1, Ordering::Relaxed);
    }
}

struct World {
    root: PathBuf,
    server: Arc<Mutex<Server>>,
    connection: Arc<Connection>,
    downloads: Arc<Downloads>,
    seen: Arc<Seen>,
}

impl World {
    async fn new() -> Self {
        static COUNT: AtomicU32 = AtomicU32::new(0);
        let root = std::env::temp_dir().join(format!(
            "archieve-renewal-{}-{}",
            std::process::id(),
            COUNT.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = fs::remove_dir_all(&root);
        let server = Arc::new(Mutex::new(Server {
            status: 200,
            size: None,
            signature: Some(SIGNED.into()),
            installer: INSTALLER.into(),
            loads: 0,
            asked: 0,
        }));
        let shared = server.clone();
        let address = serve(move |request| {
            let mut server = shared.lock().unwrap();
            let (status, body) = match request.split(' ').nth(1).unwrap_or_default() {
                "/api/status" => (200, br#"{"setupRequired":false}"#.to_vec()),
                "/api/client" => {
                    server.asked += 1;
                    let size = server.size.unwrap_or(server.installer.len() as u64);
                    let offer = serde_json::json!({
                        "installer": { "name": "../../boese.exe", "size": size },
                        "signature": server.signature,
                    });
                    (server.status, offer.to_string().into_bytes())
                }
                "/api/client/installer" => {
                    server.loads += 1;
                    (200, server.installer.clone())
                }
                _ => (404, Vec::new()),
            };
            let mut answer = format!(
                "HTTP/1.1 {status} X\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                body.len()
            )
            .into_bytes();
            answer.extend(body);
            answer
        })
        .await;
        let file = root.join("connection.json");
        let saved =
            serde_json::json!({ "server": format!("http://{address}"), "session": "geheim" });
        write_json(&file, &saved).unwrap();
        Self {
            server,
            connection: Arc::new(Connection::load(file)),
            downloads: Arc::new(Downloads::load(&root)),
            seen: Arc::default(),
            root,
        }
    }

    /// A client of this build, as after a start.
    fn client(&self, build: Option<u64>) -> Renewal {
        let mut renewal = Renewal::with_key(
            self.root.join("renewal"),
            build,
            PublicKey::from_base64(PUBLIC).unwrap(),
            "windows-x86_64".into(),
            self.connection.clone(),
            self.downloads.clone(),
            Box::new(Fake(self.seen.clone())),
        );
        let ms = Duration::from_millis;
        renewal.timing = Timing {
            start: ms(10),
            hour: ms(10),
            later: ms(20),
            later_longest: ms(80),
            bad: ms(200),
            bad_longest: Duration::from_secs(60),
            tick: ms(10),
            hidden: ms(50),
        };
        renewal
    }

    fn server(&self) -> std::sync::MutexGuard<'_, Server> {
        self.server.lock().unwrap()
    }

    fn files(&self) -> Vec<String> {
        let mut files: Vec<String> = fs::read_dir(self.root.join("renewal"))
            .into_iter()
            .flatten()
            .map(|entry| entry.unwrap().file_name().into_string().unwrap())
            .collect();
        files.sort();
        files
    }

    /// Puts an installer there as an earlier run would have.
    fn put(&self, build: u64, installer: &[u8], signature: &str) {
        let folder = self.root.join("renewal");
        fs::create_dir_all(&folder).unwrap();
        fs::write(folder.join(format!("{build}.exe")), installer).unwrap();
        fs::write(folder.join(format!("{build}.minisig")), signature).unwrap();
    }
}

async fn until(what: &str, done: impl Fn() -> bool) {
    for _ in 0..500 {
        if done() {
            return;
        }
        tokio::time::sleep(Duration::from_millis(10)).await;
    }
    panic!("never happened: {what}");
}

#[test]
fn the_build_and_the_key_are_read_strictly() {
    assert_eq!(number("412"), Some(412));
    for wrong in ["", "0", "-1", "+1", " 1", "1a", "99999999999999999999"] {
        assert_eq!(number(wrong), None, "{wrong:?}");
    }
    PublicKey::decode(KEY).expect("update.pub is a key of minisign");
}

#[test]
fn only_the_exact_comment_counts() {
    let comment = |text| Comment::parse(text);
    assert_eq!(
        comment("archieve-client target:windows-x86_64 version:0.1.0 build:412"),
        Some(Comment {
            target: "windows-x86_64".into(),
            version: "0.1.0".into(),
            build: 412,
        })
    );
    let long = format!(
        "archieve-client target:a version:{} build:1",
        "1".repeat(33)
    );
    for wrong in [
        "",
        "timestamp:1 file:setup.exe hashed",
        "archieve-server target:a version:1 build:1",
        "archieve-client target:a version:1",
        "archieve-client target:a build:1 version:1",
        "archieve-client target:a version:1 build:1 more",
        "archieve-client target:a version:1 build:1 ",
        "archieve-client  target:a version:1 build:1",
        "archieve-client target:a version: build:1",
        "archieve-client target:a version:<b> build:1",
        "archieve-client target:a version:1\u{202e} build:1",
        "archieve-client target:a version:1 build:0",
        "archieve-client target:a version:1 build:+2",
        &long,
    ] {
        assert_eq!(comment(wrong), None, "{wrong:?}");
    }
}

#[tokio::test]
async fn only_what_was_signed_for_this_computer_and_is_newer_passes() {
    let world = World::new().await;
    let file = world.root.join("setup");
    fs::write(&file, INSTALLER).unwrap();
    let client = world.client(Some(411));
    assert_eq!(client.check_file(&file, SIGNED).unwrap().build, 412);
    // The same build and an older one.
    for own in [412, 500] {
        assert!(world.client(Some(own)).check_file(&file, SIGNED).is_none());
    }
    for wrong in [
        OTHER_TARGET,
        LEGACY,
        FOREIGN,
        "nothing",
        // A changed comment.
        &SIGNED.replace("build:412", "build:999"),
        // The comment of one with the signature of another.
        &SIGNED.replace("version:0.1.0 build:412", "version:0.2.0 build:413"),
    ] {
        assert!(client.check_file(&file, wrong).is_none(), "{wrong}");
    }
    let mut changed = INSTALLER.to_vec();
    changed[12] ^= 1;
    fs::write(&file, changed).unwrap();
    assert!(client.check_file(&file, SIGNED).is_none());
}

#[tokio::test]
async fn a_newer_version_is_loaded_and_ready() {
    let world = World::new().await;
    let client = world.client(Some(411));
    assert_eq!(client.status().state, State::Unknown);
    assert_eq!(client.check().await, Outcome::Settled);
    let status = client.status();
    assert_eq!(status.state, State::Ready);
    assert_eq!(status.next.as_deref(), Some("0.1.0"));
    assert_eq!(status.next_build, Some(412));
    assert_eq!(world.files(), ["412.exe", "412.minisig"]);
    assert!(world.seen.changes.load(Ordering::Relaxed) >= 2);

    // Not loaded again, also not after a restart.
    assert_eq!(client.check().await, Outcome::Settled);
    let client = world.client(Some(411));
    assert_eq!(client.status().state, State::Ready);
    assert_eq!(client.check().await, Outcome::Settled);
    assert_eq!(world.server().loads, 1);

    // Something newer replaces it.
    world.server().signature = Some(NEWER.into());
    assert_eq!(client.check().await, Outcome::Settled);
    assert_eq!(client.status().next_build, Some(413));
    assert_eq!(world.files(), ["413.exe", "413.minisig"]);
}

#[tokio::test]
async fn nothing_newer_is_only_said_after_an_answer() {
    let world = World::new().await;
    let client = world.client(Some(412));
    // An older server, one for another system, and one that is not well.
    for signature in [None, Some(OTHER_TARGET.to_owned())] {
        world.server().signature = signature;
        assert_eq!(client.check().await, Outcome::Settled);
        assert_eq!(client.status().state, State::Unknown);
    }
    world.server().signature = Some(SIGNED.into());
    world.server().status = 503;
    assert_eq!(client.check().await, Outcome::Later);
    world.server().status = 401;
    assert_eq!(client.check().await, Outcome::Settled);
    assert_eq!(client.status().state, State::Unknown);
    world.server().status = 200;
    assert_eq!(client.check().await, Outcome::Settled);
    assert_eq!(client.status().state, State::Current);
    assert_eq!(world.server().loads, 0);

    // Without a session, nothing is asked.
    let asked = world.server().asked;
    world.connection.disconnect().unwrap();
    assert_eq!(client.check().await, Outcome::Settled);
    assert_eq!(world.server().asked, asked);
}

#[tokio::test]
async fn what_is_not_right_is_not_kept() {
    let world = World::new().await;
    let client = world.client(Some(411));
    let size = INSTALLER.len() as u64;
    // A wrong size, a changed file and a changed comment.
    for (named, installer, signature) in [
        (Some(size - 1), INSTALLER.to_vec(), SIGNED.to_owned()),
        (Some(size + 1), INSTALLER.to_vec(), SIGNED.to_owned()),
        (None, b"#!/bin/sh\nrm -rf /\n".to_vec(), SIGNED.to_owned()),
        (None, INSTALLER.to_vec(), SIGNED.replace("412", "999")),
    ] {
        {
            let mut server = world.server();
            server.size = named;
            server.installer = installer;
            server.signature = Some(signature);
        }
        assert_eq!(client.check().await, Outcome::Bad);
        assert_eq!(client.status().state, State::Unknown);
        assert!(world.files().is_empty(), "{:?}", world.files());
    }
    // These are not even loaded.
    let loads = world.server().loads;
    for (named, signature) in [
        (Some(LARGEST + 1), SIGNED),
        (Some(0), SIGNED),
        (None, FOREIGN),
        (None, LEGACY),
        (None, "nothing"),
    ] {
        world.server().size = named;
        world.server().signature = Some(signature.into());
        assert_eq!(client.check().await, Outcome::Bad, "{signature}");
    }
    assert_eq!(world.server().loads, loads);
}

#[tokio::test]
async fn a_wrong_installer_is_not_loaded_over_and_over() {
    let world = World::new().await;
    world.server().installer = b"wrong".to_vec();
    let client = Arc::new(world.client(Some(411)));
    let running = tokio::spawn(client.run());
    tokio::time::sleep(Duration::from_millis(800)).await;
    running.abort();
    // After 10 ms, 210 ms and 610 ms.
    let loads = world.server().loads;
    assert!((1..=3).contains(&loads), "{loads}");
}

#[tokio::test]
async fn automatic_attempts_are_counted() {
    let world = World::new().await;
    // Cannot be run, as a program of another system.
    world.put(412, INSTALLER, SIGNED);
    let client = world.client(Some(411));
    for count in 1..=MOST_ATTEMPTS {
        assert_eq!(client.status().state, State::Ready);
        assert!(client.count(412));
        assert_eq!(client.tried(412), count);
    }
    assert!(!client.count(412));
    // Also after a restart, and nothing runs by itself anymore.
    let client = world.client(Some(411));
    let status = client.status();
    assert_eq!(status.state, State::Failed);
    assert_eq!(status.problem, Some(NOT_APPLIED));
    assert!(!client.apply_at_start(false));
    client.apply_on_exit();
    assert_eq!(client.apply(Occasion::Background), Ok(false));
    assert!(!world.root.join("renewal/412.exe.args").exists());
    // Another build counts anew.
    assert!(client.count(413));
    // Once the new build runs, all is cleared away.
    fs::write(world.root.join("renewal/414.part"), "half").unwrap();
    let client = world.client(Some(413));
    assert!(world.files().is_empty(), "{:?}", world.files());
    assert_eq!(client.status().state, State::Unknown);
}

#[tokio::test]
async fn without_a_note_nothing_is_tried() {
    let world = World::new().await;
    world.put(412, INSTALLER, SIGNED);
    // A folder where the note belongs can be neither read nor written.
    fs::create_dir(world.root.join("renewal/attempts.json")).unwrap();
    let client = world.client(Some(411));
    assert!(!client.apply_at_start(false));
    assert_eq!(client.apply(Occasion::Background), Ok(false));
}

#[tokio::test]
async fn a_client_built_by_oneself_leaves_everything_alone() {
    let world = World::new().await;
    world.put(412, INSTALLER, SIGNED);
    let client = Arc::new(world.client(None));
    assert_eq!(client.status().state, State::Off);
    assert!(!client.apply_at_start(false));
    client.apply_on_exit();
    assert_eq!(client.check().await, Outcome::Settled);
    client.clone().run().await;
    assert_eq!(world.files(), ["412.exe", "412.minisig"]);
    assert_eq!(world.server().asked, 0);
}

#[tokio::test]
async fn a_file_that_was_changed_later_is_not_run() {
    let world = World::new().await;
    world.put(412, INSTALLER, SIGNED);
    let client = world.client(Some(411));
    fs::write(world.root.join("renewal/412.exe"), "#!/bin/sh\n").unwrap();
    assert_eq!(client.apply_now(), Err(DAMAGED.into()));
    assert!(world.files().is_empty());
    assert_eq!(client.status().state, State::Unknown);
    assert_eq!(client.apply_now(), Err(NOTHING_READY.into()));
}

#[tokio::test]
async fn the_button_waits_for_what_goes_on() {
    let world = World::new().await;
    world.put(412, INSTALLER, SIGNED);
    let client = Arc::new(world.client(Some(411)));
    world.seen.occupied.store(true, Ordering::Relaxed);
    assert_eq!(client.apply_now(), Err("Spiel".into()));
    world.seen.occupied.store(false, Ordering::Relaxed);
    let downloading = client.downloading();
    assert_eq!(client.apply_now(), Err(DOWNLOADING.into()));
    drop(downloading);
    client.set_playing(true);
    assert_eq!(client.apply_now(), Err(PLAYING.into()));
    assert_eq!(world.seen.quits.load(Ordering::Relaxed), 0);
}

#[test]
fn the_installer_gets_its_arguments() {
    let arguments = |occasion: Occasion| occasion.arguments().join(" ");
    assert_eq!(arguments(Occasion::Button), "/P /R /UPDATE");
    assert_eq!(
        arguments(Occasion::Start { hidden: false }),
        "/P /R /UPDATE"
    );
    assert_eq!(
        arguments(Occasion::Start { hidden: true }),
        "/S /R /UPDATE /ARGS --hidden"
    );
    assert_eq!(
        arguments(Occasion::Background),
        "/S /R /UPDATE /ARGS --hidden"
    );
    assert_eq!(arguments(Occasion::Exit), "/S /UPDATE");
}

/// What the script that stands for the installer was given.
#[cfg(unix)]
async fn run_with(world: &World) -> String {
    let file = world.root.join("renewal/412.exe.args");
    until("the installer runs", || {
        fs::read_to_string(&file).is_ok_and(|a| a.ends_with('\n'))
    })
    .await;
    fs::read_to_string(file).unwrap().trim_end().to_owned()
}

#[cfg(unix)]
#[tokio::test]
async fn closing_installs_once_and_not_after_another_installer() {
    let world = World::new().await;
    let client = world.client(Some(411));
    client.check().await;
    client.apply_on_exit();
    assert_eq!(run_with(&world).await, "/S /UPDATE");
    assert_eq!(client.tried(412), 1);
    // Only one installer per run.
    assert_eq!(client.apply(Occasion::Background), Ok(false));
    client.apply_on_exit();
    assert_eq!(client.tried(412), 1);
}

#[cfg(unix)]
#[tokio::test]
async fn the_next_start_installs_before_anything_shows() {
    let world = World::new().await;
    world.put(412, INSTALLER, SIGNED);
    assert!(world.client(Some(411)).apply_at_start(true));
    assert_eq!(run_with(&world).await, "/S /R /UPDATE /ARGS --hidden");
}

#[cfg(unix)]
#[tokio::test]
async fn the_button_installs_and_ends_the_app() {
    let world = World::new().await;
    world.put(412, INSTALLER, SIGNED);
    let client = world.client(Some(411));
    client.apply_now().unwrap();
    assert_eq!(run_with(&world).await, "/P /R /UPDATE");
    assert_eq!(world.seen.quits.load(Ordering::Relaxed), 1);
    // The button does not count.
    assert_eq!(client.tried(412), 0);
}

#[cfg(unix)]
#[tokio::test]
async fn waits_hidden_and_quiet_before_installing_by_itself() {
    let world = World::new().await;
    let client = Arc::new(world.client(Some(411)));
    let running = tokio::spawn(client.clone().run());
    until("loaded", || client.status().state == State::Ready).await;
    let pause = || tokio::time::sleep(Duration::from_millis(150));
    // The window shows.
    pause().await;
    assert_eq!(client.tried(412), 0);
    client.set_playing(true);
    world.seen.hidden.store(true, Ordering::Relaxed);
    pause().await;
    assert_eq!(client.tried(412), 0);
    client.set_playing(false);
    assert_eq!(run_with(&world).await, "/S /R /UPDATE /ARGS --hidden");
    until("the app ends", || {
        world.seen.quits.load(Ordering::Relaxed) == 1
    })
    .await;
    running.abort();
}

#[tokio::test]
async fn nothing_is_loaded_while_a_game_runs() {
    let world = World::new().await;
    world.downloads.set_running(true);
    let client = Arc::new(world.client(Some(411)));
    let running = tokio::spawn(client.clone().run());
    tokio::time::sleep(Duration::from_millis(200)).await;
    assert_eq!(world.server().asked, 0);
    world.downloads.set_running(false);
    until("ready", || client.status().state == State::Ready).await;
    running.abort();

    // A check that was on its way loads nothing either.
    world.server().signature = Some(NEWER.into());
    world.downloads.set_running(true);
    let checking = client.clone();
    let checking = tokio::spawn(async move { checking.check().await });
    until("asked", || world.server().loads == 2).await;
    tokio::time::sleep(Duration::from_millis(100)).await;
    assert_eq!(world.files(), ["412.exe", "412.minisig", "413.part"]);

    world.downloads.set_running(false);
    assert_eq!(checking.await.unwrap(), Outcome::Settled);
    assert_eq!(world.files(), ["413.exe", "413.minisig"]);
}
