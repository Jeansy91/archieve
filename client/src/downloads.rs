//! What the user allows downloads to do: how fast they may be, and whether they wait while a
//! game runs.

use std::{
    fs,
    path::{Path, PathBuf},
    sync::{Mutex, MutexGuard},
    time::Duration,
};

use serde::{Deserialize, Serialize};
use tokio::{sync::watch, time::Instant};

use crate::connection::{NOT_SAVED, write_json};

/// In bytes per second.
const SLOWEST: u64 = 100_000;
const FASTEST: u64 = 10_000_000_000;
const WRONG_LIMIT: &str = "Gib eine Geschwindigkeit zwischen 0,1 und 10.000 MB/s ein.";
/// So much of an idle time may be caught up with.
const CREDIT: Duration = Duration::from_millis(250);

#[derive(Clone, Copy, PartialEq, Debug, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct Settings {
    /// Bytes per second, for all downloads together. None for no limit.
    pub limit: Option<u64>,
    pub pause_while_playing: bool,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            limit: None,
            pause_while_playing: true,
        }
    }
}

#[derive(Clone, Copy)]
struct State {
    settings: Settings,
    /// A game runs.
    running: bool,
}

impl State {
    fn paused(&self) -> bool {
        self.running && self.settings.pause_while_playing
    }
}

/// What arrived, and how much of it the limit has covered by now. Both only grow, so whoever
/// came first is also done first.
struct Budget {
    arrived: f64,
    paid: f64,
    /// When `paid` was brought up to date.
    at: Instant,
}

impl Budget {
    fn refill(&mut self, limit: Option<u64>) {
        let now = Instant::now();
        self.paid = match limit {
            Some(limit) => {
                let limit = limit as f64;
                let paid = self.paid + (now - self.at).as_secs_f64() * limit;
                paid.min(self.arrived + CREDIT.as_secs_f64() * limit)
            }
            None => self.arrived,
        };
        self.at = now;
    }
}

pub struct Downloads {
    file: PathBuf,
    state: watch::Sender<State>,
    /// Also held while saving, so that one change is done before the next.
    budget: Mutex<Budget>,
}

impl Downloads {
    pub fn load(folder: &Path) -> Self {
        let file = folder.join("downloads.json");
        let mut settings: Settings = fs::read(&file)
            .ok()
            .and_then(|bytes| serde_json::from_slice(&bytes).ok())
            .unwrap_or_default();
        settings.limit = settings.limit.filter(allowed);
        let state = State {
            settings,
            running: false,
        };
        Self {
            file,
            state: watch::channel(state).0,
            budget: Mutex::new(Budget {
                arrived: 0.0,
                paid: 0.0,
                at: Instant::now(),
            }),
        }
    }

    pub fn settings(&self) -> Settings {
        self.state.borrow().settings
    }

    pub fn set(&self, settings: Settings) -> Result<(), String> {
        if settings.limit.is_some_and(|limit| !allowed(&limit)) {
            return Err(WRONG_LIMIT.into());
        }
        let mut budget = self.budget();
        write_json(&self.file, &settings).map_err(|_| NOT_SAVED)?;
        // What passed until now counts at the old limit.
        budget.refill(self.settings().limit);
        self.state.send_modify(|state| state.settings = settings);
        Ok(())
    }

    /// Whether a game runs.
    pub fn set_running(&self, running: bool) {
        self.state.send_if_modified(|state| {
            let changed = state.running != running;
            state.running = running;
            changed
        });
    }

    pub fn paused(&self) -> bool {
        self.state.borrow().paused()
    }

    /// Returns once downloads are paused.
    pub async fn until_paused(&self) {
        // The sender lives as long as this does.
        let _ = self.state.subscribe().wait_for(State::paused).await;
    }

    /// Returns once downloads are not paused.
    pub async fn resumed(&self) {
        let _ = self.state.subscribe().wait_for(|s| !s.paused()).await;
    }

    /// Takes note of bytes that arrived, and waits until the limit allows the next ones.
    pub async fn spend(&self, bytes: usize) {
        let mut changes = self.state.subscribe();
        let due = {
            let mut budget = self.budget();
            budget.refill(self.settings().limit);
            budget.arrived += bytes as f64;
            budget.arrived
        };
        loop {
            changes.borrow_and_update();
            let wait = {
                let mut budget = self.budget();
                let Some(limit) = self.settings().limit else {
                    budget.refill(None);
                    return;
                };
                budget.refill(Some(limit));
                if budget.paid >= due {
                    return;
                }
                Duration::from_secs_f64((due - budget.paid) / limit as f64)
            };
            tokio::select! {
                // The timer is not finer, and a shorter wait could round to nothing.
                _ = tokio::time::sleep(wait.max(Duration::from_millis(1))) => {}
                _ = changes.changed() => {}
            }
        }
    }

    fn budget(&self) -> MutexGuard<'_, Budget> {
        self.budget.lock().unwrap()
    }
}

fn allowed(limit: &u64) -> bool {
    (SLOWEST..=FASTEST).contains(limit)
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::sync::{
        Arc,
        atomic::{AtomicU32, Ordering},
    };

    pub(crate) fn folder() -> PathBuf {
        static COUNT: AtomicU32 = AtomicU32::new(0);
        let name = format!(
            "archieve-downloads-{}-{}",
            std::process::id(),
            COUNT.fetch_add(1, Ordering::Relaxed)
        );
        let folder = std::env::temp_dir().join(name);
        let _ = fs::remove_dir_all(&folder);
        folder
    }

    /// Downloads with this limit, saved nowhere that matters.
    pub(crate) fn limited(limit: Option<u64>) -> Arc<Downloads> {
        let downloads = Downloads::load(&folder());
        let settings = Settings {
            limit,
            ..Settings::default()
        };
        downloads.set(settings).unwrap();
        Arc::new(downloads)
    }

    fn limit(limit: u64) -> Settings {
        Settings {
            limit: Some(limit),
            pause_while_playing: false,
        }
    }

    #[test]
    fn settings_are_saved_and_checked() {
        let folder = folder();
        let downloads = Downloads::load(&folder);
        assert_eq!(downloads.settings(), Settings::default());
        assert!(downloads.settings().pause_while_playing);
        for good in [SLOWEST, FASTEST] {
            downloads.set(limit(good)).unwrap();
            assert_eq!(Downloads::load(&folder).settings(), limit(good));
        }
        for wrong in [0, SLOWEST - 1, FASTEST + 1] {
            assert_eq!(downloads.set(limit(wrong)).unwrap_err(), WRONG_LIMIT);
        }
        assert_eq!(downloads.settings(), limit(FASTEST));
        let file = folder.join("downloads.json");
        let saved: serde_json::Value = serde_json::from_slice(&fs::read(&file).unwrap()).unwrap();
        assert_eq!(saved["pauseWhilePlaying"], false);

        fs::write(&file, r#"{"limit":5}"#).unwrap();
        assert_eq!(Downloads::load(&folder).settings(), Settings::default());
        for damaged in ["{", r#"{"limit":"viel"}"#] {
            fs::write(&file, damaged).unwrap();
            assert_eq!(Downloads::load(&folder).settings(), Settings::default());
        }

        // A folder in the way of the file.
        fs::remove_file(&file).unwrap();
        fs::create_dir_all(file.join("x")).unwrap();
        assert_eq!(downloads.set(limit(SLOWEST)).unwrap_err(), NOT_SAVED);
        assert_eq!(downloads.settings(), limit(FASTEST));
    }

    #[test]
    fn only_a_running_game_pauses_and_only_if_wanted() {
        let downloads = limited(None);
        assert!(!downloads.paused());
        downloads.set_running(true);
        assert!(downloads.paused());
        downloads.set(limit(SLOWEST)).unwrap();
        assert!(!downloads.paused());
        downloads.set(Settings::default()).unwrap();
        assert!(downloads.paused());
        downloads.set_running(false);
        assert!(!downloads.paused());
    }

    const MB: usize = 1_000_000;

    /// How long it takes to spend so many pieces of a tenth of a megabyte, in each of several
    /// downloads at once.
    async fn spending(downloads: &Arc<Downloads>, spenders: usize, pieces: usize) -> Duration {
        let started = Instant::now();
        let tasks: Vec<_> = (0..spenders)
            .map(|_| {
                let downloads = downloads.clone();
                tokio::spawn(async move {
                    for _ in 0..pieces {
                        downloads.spend(MB / 10).await;
                    }
                    Instant::now()
                })
            })
            .collect();
        let mut ends = Vec::new();
        for task in tasks {
            ends.push(task.await.unwrap() - started);
        }
        // None is left behind while the others get everything.
        let (first, last) = (ends.iter().min().unwrap(), ends.iter().max().unwrap());
        assert!(*last - *first < Duration::from_millis(500), "{ends:?}");
        *last
    }

    fn about(took: Duration, seconds: f64) {
        let expected = Duration::from_secs_f64(seconds);
        let slack = Duration::from_millis(20);
        assert!(
            (expected.saturating_sub(slack)..expected + slack).contains(&took),
            "{took:?}, not {expected:?}"
        );
    }

    #[tokio::test(start_paused = true)]
    async fn all_downloads_together_keep_the_limit() {
        let downloads = limited(Some(MB as u64));
        about(spending(&downloads, 4, 25).await, 10.0);
        // Idle time gives a quarter of a second, and no more.
        tokio::time::sleep(Duration::from_secs(60)).await;
        about(spending(&downloads, 1, 10).await, 0.75);
    }

    #[tokio::test(start_paused = true)]
    async fn a_new_limit_counts_for_who_is_waiting() {
        for (next, seconds) in [(None, 1.0), (Some(10 * MB as u64), 1.9)] {
            let downloads = limited(Some(MB as u64));
            let started = Instant::now();
            let waiting = downloads.clone();
            let waiting = tokio::spawn(async move { waiting.spend(10 * MB).await });
            tokio::time::sleep(Duration::from_secs(1)).await;
            let settings = Settings {
                limit: next,
                ..Settings::default()
            };
            downloads.set(settings).unwrap();
            waiting.await.unwrap();
            about(started.elapsed(), seconds);
            // The debt is gone with the limit.
            if next.is_none() {
                downloads.set(limit(MB as u64)).unwrap();
                let started = Instant::now();
                downloads.spend(MB).await;
                about(started.elapsed(), 1.0);
            }
        }
    }

    #[tokio::test(start_paused = true)]
    async fn waiting_for_a_game_to_end() {
        let downloads = limited(None);
        downloads.resumed().await;
        downloads.set_running(true);
        downloads.until_paused().await;
        let later = downloads.clone();
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_secs(3600)).await;
            later.set_running(false);
        });
        let started = Instant::now();
        downloads.resumed().await;
        about(started.elapsed(), 3600.0);
    }
}
