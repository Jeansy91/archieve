//! Files of the server, read like local ones.

use std::{
    io::{self, Read, Seek, SeekFrom},
    sync::Arc,
    time::Duration,
};

use bytes::Bytes;
use reqwest::{Response, StatusCode, header};
use tokio::{runtime::Handle, sync::watch};

use crate::{
    connection::{Target, UNREACHABLE},
    downloads::Downloads,
    unpack::STOPPED,
};

pub const CHANGED: &str =
    "Die Dateien auf dem Server haben sich gerade geändert. Versuche es noch einmal.";

/// A 7z block with BCJ2 reads four streams in turns.
const CURSORS: usize = 4;
/// Many readers only look at a few bytes, so a new cursor does not ask for everything at once.
const FIRST: u64 = 1 << 20;
/// Up to this far ahead, reading on is cheaper than a new request.
const SKIP: u64 = 64 << 10;
const ATTEMPTS: u32 = 6;

/// A file of the server. Blocks, so it belongs on a thread of `spawn_blocking`.
/// Archive libraries wrap errors, so the first failure is kept for `failure`.
pub struct Remote {
    target: Target,
    size: u64,
    version: String,
    runtime: Handle,
    stop: watch::Receiver<bool>,
    downloads: Arc<Downloads>,
    position: u64,
    /// The one used last is at the end.
    cursors: Vec<Cursor>,
    /// In a row, without a byte in between.
    failures: u32,
    /// The wait before the third attempt is four times this, and then doubles.
    delay: Duration,
    /// Nothing is tried anymore after this.
    failed: Option<Failure>,
}

struct Cursor {
    /// Where `buffer` begins in the file.
    start: u64,
    /// The piece that arrived last, kept whole for small steps back.
    buffer: Bytes,
    /// Where the first request ends. Whoever reads on beyond it gets the rest in one.
    bound: u64,
    /// The open answer, and where it ends.
    response: Option<(Response, u64)>,
}

impl Cursor {
    /// The position of the next byte from the server.
    fn next(&self) -> u64 {
        self.start + self.buffer.len() as u64
    }
}

#[derive(Clone)]
enum Failure {
    Server(String),
    NoRanges,
    Stopped,
}

impl Failure {
    fn error(&self) -> io::Error {
        io::Error::other(match self {
            Self::Server(text) => text.clone(),
            Self::NoRanges => "the server does not send ranges".into(),
            Self::Stopped => STOPPED.into(),
        })
    }
}

impl Remote {
    /// `stop`: everything that waits ends promptly with `STOPPED` when it becomes true.
    pub fn new(
        target: Target,
        size: u64,
        version: &str,
        runtime: Handle,
        stop: watch::Receiver<bool>,
        downloads: Arc<Downloads>,
    ) -> Self {
        Self {
            target,
            size,
            version: version.into(),
            runtime,
            stop,
            downloads,
            position: 0,
            cursors: Vec::new(),
            failures: 0,
            delay: Duration::from_secs(1),
            failed: None,
        }
    }

    /// The text for the user if a read failed because of the server or the connection, otherwise None.
    pub fn failure(&self) -> Option<String> {
        match &self.failed {
            Some(Failure::Server(text)) => Some(text.clone()),
            _ => None,
        }
    }

    /// Whether the server answered a range request with the whole file, so that the archive has to be loaded in the old way.
    pub fn lacks_ranges(&self) -> bool {
        matches!(self.failed, Some(Failure::NoRanges))
    }

    /// Drops the open answers, so that they take up nothing of a shared connection. Reading on
    /// asks again.
    pub fn release(&mut self) {
        for cursor in &mut self.cursors {
            cursor.response = None;
        }
    }

    /// Takes out the cursor that gets to the position with the least effort, or makes a new one.
    fn cursor(&mut self) -> Cursor {
        let position = self.position;
        let cursors = &self.cursors;
        let found = cursors
            .iter()
            .position(|c| (c.start..c.next()).contains(&position))
            .or_else(|| {
                (0..cursors.len())
                    .filter(|&i| {
                        position
                            .checked_sub(cursors[i].next())
                            .is_some_and(|gap| gap <= SKIP)
                    })
                    .max_by_key(|&i| cursors[i].next())
            });
        if let Some(index) = found {
            return self.cursors.remove(index);
        }
        if self.cursors.len() == CURSORS {
            self.cursors.remove(0);
        }
        Cursor {
            start: position,
            buffer: Bytes::new(),
            bound: position.saturating_add(FIRST).min(self.size),
            response: None,
        }
    }

    fn wait<F: Future>(&self, future: F) -> Result<F::Output, Failure> {
        let mut stop = self.stop.clone();
        self.runtime.block_on(async {
            tokio::select! {
                biased;
                _ = stop.wait_for(|stop| *stop) => Err(Failure::Stopped),
                output = future => Ok(output),
            }
        })
    }

    /// Replaces the buffer of the cursor with the piece that follows it.
    fn receive(&mut self, cursor: &mut Cursor) -> Result<(), Failure> {
        let next = cursor.next();
        cursor.response.take_if(|(_, end)| *end == next);
        loop {
            if self.downloads.paused() {
                // Unread answers would block every other request to the server for hours, as
                // they share one connection.
                cursor.response = None;
                self.release();
                self.wait(self.downloads.resumed())?;
            }
            if cursor.response.is_none() {
                if self.failures >= ATTEMPTS {
                    return Err(Failure::Server(UNREACHABLE.into()));
                }
                // At once the first time: servers cut off connections that are idle for a while.
                if self.failures > 1 {
                    let pause = self.delay * (1 << self.failures);
                    self.wait(async { tokio::time::sleep(pause).await })?;
                }
                let bound = (next < cursor.bound).then_some(cursor.bound);
                let last = bound.map(|end| end - 1);
                match self.wait(self.target.range(next, last, &self.version))? {
                    Ok(response) => {
                        let end = self.check(&response, next, bound.unwrap_or(self.size))?;
                        cursor.response = Some((response, end));
                    }
                    Err(None) => {
                        self.failures += 1;
                        continue;
                    }
                    Err(Some(text)) => return Err(Failure::Server(text)),
                }
            }
            let (response, end) = cursor.response.as_mut().expect("just opened");
            match self.wait(response.chunk())? {
                Ok(Some(bytes)) => {
                    if bytes.len() as u64 > *end - next {
                        return Err(Failure::Server(CHANGED.into()));
                    }
                    if !bytes.is_empty() {
                        self.wait(self.downloads.spend(bytes.len()))?;
                        cursor.start = next;
                        cursor.buffer = bytes;
                        self.failures = 0;
                        return Ok(());
                    }
                }
                // Broken off, also by a server that got tired of waiting for us.
                Ok(None) | Err(_) => {
                    cursor.response = None;
                    self.failures += 1;
                }
            }
        }
    }

    /// Whether the answer is the piece that was asked for, and where it ends.
    fn check(&self, response: &Response, begin: u64, asked: u64) -> Result<u64, Failure> {
        let changed = || Failure::Server(CHANGED.into());
        let tag = format!("\"{}\"", self.version);
        let answered = response.headers().get(header::ETAG);
        if answered.is_some_and(|answered| answered.as_bytes() != tag.as_bytes()) {
            return Err(changed());
        }
        match response.status() {
            StatusCode::PARTIAL_CONTENT => {}
            StatusCode::OK => return Err(Failure::NoRanges),
            _ => return Err(changed()),
        }
        let range = || {
            let value = response.headers().get(header::CONTENT_RANGE)?;
            let (range, size) = value
                .to_str()
                .ok()?
                .strip_prefix("bytes ")?
                .split_once('/')?;
            let (first, last) = range.split_once('-')?;
            let number = |text: &str| text.parse::<u64>().ok();
            Some((number(first)?, number(last)?, number(size)?))
        };
        match range() {
            Some((first, last, size))
                if first == begin && size == self.size && (begin..asked).contains(&last) =>
            {
                Ok(last + 1)
            }
            _ => Err(changed()),
        }
    }
}

impl Read for Remote {
    fn read(&mut self, out: &mut [u8]) -> io::Result<usize> {
        if let Some(failure) = &self.failed {
            return Err(failure.error());
        }
        if out.is_empty() || self.position >= self.size {
            return Ok(0);
        }
        let mut cursor = self.cursor();
        while cursor.next() <= self.position {
            if let Err(failure) = self.receive(&mut cursor) {
                let error = failure.error();
                self.failed = Some(failure);
                return Err(error);
            }
        }
        let rest = &cursor.buffer[(self.position - cursor.start) as usize..];
        let count = rest.len().min(out.len());
        out[..count].copy_from_slice(&rest[..count]);
        self.position += count as u64;
        self.cursors.push(cursor);
        Ok(count)
    }
}

impl Seek for Remote {
    fn seek(&mut self, to: SeekFrom) -> io::Result<u64> {
        let position = match to {
            SeekFrom::Start(position) => Some(position),
            SeekFrom::End(offset) => self.size.checked_add_signed(offset),
            SeekFrom::Current(offset) => self.position.checked_add_signed(offset),
        };
        self.position = position.ok_or(io::ErrorKind::InvalidInput)?;
        Ok(self.position)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        connection::{Connection, tests::serve},
        downloads::tests::limited,
    };
    use std::{
        io::{Cursor as Memory, Write},
        sync::{
            Mutex,
            atomic::{AtomicU32, Ordering},
        },
        time::Instant,
    };

    const MIB: usize = 1 << 20;

    fn data(length: usize) -> Vec<u8> {
        (0..length as u32)
            .map(|i| (i.wrapping_mul(2_654_435_761) >> 13) as u8)
            .collect()
    }

    fn target(address: &str) -> Target {
        static COUNT: AtomicU32 = AtomicU32::new(0);
        let name = format!(
            "archieve-remote-{}-{}.json",
            std::process::id(),
            COUNT.fetch_add(1, Ordering::Relaxed)
        );
        let file = std::env::temp_dir().join(name);
        let saved =
            serde_json::json!({ "server": format!("http://{address}/"), "session": "geheim" });
        std::fs::write(&file, saved.to_string()).unwrap();
        let target = Connection::load(file.clone()).target("/api/file").unwrap();
        std::fs::remove_file(file).unwrap();
        target
    }

    fn open(address: &str, size: usize) -> (Remote, watch::Sender<bool>) {
        let (sender, stop) = watch::channel(false);
        let mut remote = Remote::new(
            target(address),
            size as u64,
            "v1",
            Handle::current(),
            stop,
            limited(None),
        );
        remote.delay = Duration::from_millis(1);
        (remote, sender)
    }

    fn answer(status: &str, headers: &str, length: usize, body: &[u8]) -> Vec<u8> {
        let mut bytes = format!(
            "HTTP/1.1 {status}\r\n{headers}Content-Length: {length}\r\nConnection: close\r\n\r\n"
        )
        .into_bytes();
        bytes.extend_from_slice(body);
        bytes
    }

    type Asked = Arc<Mutex<Vec<String>>>;

    /// Serves ranges of `content`, but never more than `most` bytes before the connection breaks.
    async fn ranges(content: Vec<u8>, most: usize) -> (String, Asked) {
        let asked = Asked::default();
        let log = asked.clone();
        let address = serve(move |request| {
            let request = request.to_lowercase();
            assert!(request.contains("authorization: bearer geheim"));
            assert!(request.contains("if-range: \"v1\""));
            let range = request.split("range: bytes=").nth(1).unwrap();
            let range = range.split('\r').next().unwrap();
            log.lock().unwrap().push(range.to_owned());
            let (begin, end) = range.split_once('-').unwrap();
            let begin: usize = begin.parse().unwrap();
            let end = end.parse().map_or(content.len(), |end: usize| end + 1);
            let headers = format!(
                "ETag: \"v1\"\r\nContent-Range: bytes {begin}-{}/{}\r\n",
                end - 1,
                content.len()
            );
            let sent = &content[begin..end.min(begin.saturating_add(most))];
            answer("206 Partial Content", &headers, end - begin, sent)
        })
        .await;
        (address, asked)
    }

    async fn blocking<T: Send + 'static>(work: impl FnOnce() -> T + Send + 'static) -> T {
        tokio::task::spawn_blocking(work).await.unwrap()
    }

    fn piece(remote: &mut Remote, from: SeekFrom, length: usize) -> Vec<u8> {
        let mut bytes = vec![0; length];
        remote.seek(from).unwrap();
        remote.read_exact(&mut bytes).unwrap();
        bytes
    }

    #[tokio::test]
    async fn reading_on_takes_two_requests() {
        let content = data(3 * MIB);
        let (address, asked) = ranges(content.clone(), usize::MAX).await;
        let (mut remote, _stop) = open(&address, content.len());
        let read = blocking(move || {
            let mut read = Vec::new();
            remote.read_to_end(&mut read).unwrap();
            read
        })
        .await;
        assert!(read == content);
        assert_eq!(*asked.lock().unwrap(), ["0-1048575", "1048576-"]);
    }

    #[tokio::test]
    async fn positions_can_be_chosen() {
        let content = data(3 * MIB);
        let (address, asked) = ranges(content.clone(), usize::MAX).await;
        let (mut remote, _stop) = open(&address, content.len());
        blocking(move || {
            let end = content.len();
            assert!(piece(&mut remote, SeekFrom::End(-10), 10) == content[end - 10..]);
            assert_eq!(remote.read(&mut [0; 8]).unwrap(), 0);
            assert!(piece(&mut remote, SeekFrom::Start(0), 32) == content[..32]);
            // Back within what is there, and a short way ahead.
            assert!(piece(&mut remote, SeekFrom::Current(-16), 16) == content[16..32]);
            assert!(piece(&mut remote, SeekFrom::Current(1000), 16) == content[1032..1048]);
            assert!(piece(&mut remote, SeekFrom::End(-5), 5) == content[end - 5..]);
            assert!(remote.seek(SeekFrom::Current(-(end as i64) - 1)).is_err());
            assert_eq!(remote.stream_position().unwrap(), end as u64);
            assert_eq!(remote.seek(SeekFrom::End(7)).unwrap(), end as u64 + 7);
            assert_eq!(remote.read(&mut [0; 8]).unwrap(), 0);
        })
        .await;
        let expected = [format!("{}-{}", 3 * MIB - 10, 3 * MIB - 1)];
        assert_eq!(asked.lock().unwrap()[..1], expected);
        assert_eq!(asked.lock().unwrap()[1..], ["0-1048575"]);
    }

    #[tokio::test]
    async fn streams_in_turns_keep_their_requests() {
        let content = data(8 * MIB);
        let (address, asked) = ranges(content.clone(), usize::MAX).await;
        let (mut remote, _stop) = open(&address, content.len());
        blocking(move || {
            for step in 0..24 {
                for stream in 0..4 {
                    let at = stream * 2 * MIB + step * (64 << 10);
                    let read = piece(&mut remote, SeekFrom::Start(at as u64), 64 << 10);
                    assert!(read == content[at..at + (64 << 10)]);
                }
            }
        })
        .await;
        assert_eq!(asked.lock().unwrap().len(), 8);
    }

    #[tokio::test]
    async fn broken_connections_go_on_where_they_stopped() {
        let content = data(2 * MIB);
        let (address, asked) = ranges(content.clone(), 300_000).await;
        let (mut remote, _stop) = open(&address, content.len());
        let read = blocking(move || {
            let mut read = Vec::new();
            remote.read_to_end(&mut read).unwrap();
            read
        })
        .await;
        assert!(read == content);
        assert_eq!(
            asked.lock().unwrap()[..3],
            ["0-1048575", "300000-1048575", "600000-1048575"]
        );
    }

    /// Reads from a server that cannot deliver, twice. Returns what failed.
    async fn fails(address: String) -> Remote {
        let (mut remote, stop) = open(&address, 100);
        blocking(move || {
            let first = remote.read(&mut [0; 10]).unwrap_err().to_string();
            assert_eq!(remote.read(&mut [0; 10]).unwrap_err().to_string(), first);
            drop(stop);
            remote
        })
        .await
    }

    /// A server that gives the same answer to everything, and counts how often.
    async fn always(bytes: Vec<u8>) -> (String, Arc<AtomicU32>) {
        let count = Arc::new(AtomicU32::new(0));
        let counter = count.clone();
        let address = serve(move |_| {
            counter.fetch_add(1, Ordering::Relaxed);
            bytes.clone()
        })
        .await;
        (address, count)
    }

    #[tokio::test]
    async fn wrong_answers_end_it_at_once() {
        const PARTIAL: &str = "206 Partial Content";
        let range = "Content-Range: bytes 0-99/100\r\n";
        let body = [7; 100];
        for wrong in [
            answer(PARTIAL, &format!("ETag: \"v2\"\r\n{range}"), 100, &body),
            answer("200 OK", "ETag: \"v2\"\r\n", 100, &body),
            answer(PARTIAL, "Content-Range: bytes 0-99/101\r\n", 100, &body),
            answer(PARTIAL, "Content-Range: bytes 1-99/100\r\n", 99, &body[1..]),
            answer(PARTIAL, "", 100, &body),
            answer(PARTIAL, range, 101, &[7; 101]),
        ] {
            let (address, count) = always(wrong).await;
            let remote = fails(address).await;
            assert_eq!(remote.failure().as_deref(), Some(CHANGED));
            assert!(!remote.lacks_ranges());
            assert_eq!(count.load(Ordering::Relaxed), 1);
        }

        for whole in ["ETag: \"v1\"\r\n", ""] {
            let (address, count) = always(answer("200 OK", whole, 100, &body)).await;
            let remote = fails(address).await;
            assert!(remote.lacks_ranges());
            assert_eq!(remote.failure(), None);
            assert_eq!(count.load(Ordering::Relaxed), 1);
        }

        let problem = br#"{"detail":"Diese Datei gibt es nicht."}"#;
        let missing = answer("404 Not Found", "", problem.len(), problem);
        let (address, count) = always(missing).await;
        let remote = fails(address).await;
        assert_eq!(
            remote.failure().as_deref(),
            Some("Diese Datei gibt es nicht.")
        );
        assert_eq!(count.load(Ordering::Relaxed), 1);
    }

    #[tokio::test]
    async fn six_failures_in_a_row_are_enough() {
        let unavailable = answer("503 Service Unavailable", "", 0, b"");
        let nothing = answer(
            "206 Partial Content",
            "Content-Range: bytes 0-99/100\r\n",
            100,
            b"",
        );
        for broken in [unavailable, nothing] {
            let (address, count) = always(broken).await;
            let remote = fails(address).await;
            assert_eq!(remote.failure().as_deref(), Some(UNREACHABLE));
            assert_eq!(count.load(Ordering::Relaxed), 6);
        }
    }

    #[tokio::test]
    async fn stopping_ends_every_wait() {
        // One server never answers, the other is only tried again much later.
        let silent = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let (unavailable, _) = always(answer("503 Service Unavailable", "", 0, b"")).await;
        for address in [silent.local_addr().unwrap().to_string(), unavailable] {
            let (mut remote, stop) = open(&address, 100);
            remote.delay = Duration::from_secs(60);
            let started = Instant::now();
            let reading = tokio::task::spawn_blocking(move || {
                let error = remote.read(&mut [0; 10]).unwrap_err();
                assert_eq!(remote.failure(), None);
                error.to_string()
            });
            tokio::time::sleep(Duration::from_millis(50)).await;
            stop.send(true).unwrap();
            assert_eq!(reading.await.unwrap(), STOPPED);
            assert!(started.elapsed() < Duration::from_secs(1));
        }
    }

    #[tokio::test]
    async fn archives_can_be_read() {
        let content = data(MIB + 10);
        let mut writer = zip::ZipWriter::new(Memory::new(Vec::new()));
        let options = zip::write::SimpleFileOptions::default()
            .compression_method(zip::CompressionMethod::Stored);
        for (name, bytes) in [("a.bin", &content[..]), ("b/c.txt", b"hallo")] {
            writer.start_file(name, options).unwrap();
            writer.write_all(bytes).unwrap();
        }
        let packed = writer.finish().unwrap().into_inner();
        let (address, _) = ranges(packed.clone(), usize::MAX).await;
        let (remote, _stop) = open(&address, packed.len());
        blocking(move || {
            let mut archive = zip::ZipArchive::new(remote).unwrap();
            assert_eq!(archive.len(), 2);
            for (name, expected) in [("b/c.txt", &b"hallo"[..]), ("a.bin", &content)] {
                let mut read = Vec::new();
                let mut entry = archive.by_name(name).unwrap();
                entry.read_to_end(&mut read).unwrap();
                assert!(read == expected, "{name}");
            }
        })
        .await;

        let packed = include_bytes!("../tests/two-files.7z");
        let (address, _) = ranges(packed.to_vec(), usize::MAX).await;
        let (remote, _stop) = open(&address, packed.len());
        blocking(move || {
            let password = sevenz_rust2::Password::empty();
            let mut archive = sevenz_rust2::ArchiveReader::new(remote, password).unwrap();
            for name in ["a.txt", "b/c.txt"] {
                assert_eq!(archive.read_file(name).unwrap().len(), 5, "{name}");
            }
        })
        .await;
    }

    #[tokio::test]
    async fn a_pause_drops_the_answers_and_goes_on_with_a_range() {
        let content = data(3 * MIB);
        let (address, asked) = ranges(content.clone(), usize::MAX).await;
        let (mut remote, _stop) = open(&address, content.len());
        let downloads = remote.downloads.clone();
        let mut remote = blocking(move || {
            // Two cursors with open answers.
            piece(&mut remote, SeekFrom::Start(0), 10);
            piece(&mut remote, SeekFrom::Start(2 * MIB as u64), 10);
            // Another failure would be the last one.
            remote.failures = ATTEMPTS - 1;
            remote
        })
        .await;
        assert_eq!(asked.lock().unwrap().len(), 2);
        let there = remote.cursors[0].next();
        downloads.set_running(true);
        let reading = tokio::task::spawn_blocking(move || {
            let read = piece(&mut remote, SeekFrom::Start(0), MIB);
            (remote, read)
        });
        tokio::time::sleep(Duration::from_millis(200)).await;
        assert!(!reading.is_finished());
        assert_eq!(asked.lock().unwrap().len(), 2);
        downloads.set_running(false);
        let (remote, read) = reading.await.unwrap();
        assert!(read == content[..MIB]);
        assert_eq!(asked.lock().unwrap()[2], format!("{there}-1048575"));
        let open = remote.cursors.iter().filter(|c| c.response.is_some());
        assert!(open.count() <= 1);
        assert!(remote.cursors[0].response.is_none());
    }

    #[tokio::test]
    async fn stopping_ends_a_pause_and_a_wait_for_the_limit() {
        let (address, _) = ranges(data(3 * MIB), usize::MAX).await;
        for paused in [true, false] {
            let (mut remote, stop) = open(&address, 3 * MIB);
            // Too slow to ever get through.
            remote.downloads = limited(Some(100_000));
            remote.downloads.set_running(paused);
            let reading = tokio::task::spawn_blocking(move || {
                let mut all = Vec::new();
                remote.read_to_end(&mut all).unwrap_err().to_string()
            });
            tokio::time::sleep(Duration::from_millis(100)).await;
            assert!(!reading.is_finished());
            stop.send(true).unwrap();
            let ended = tokio::time::timeout(Duration::from_secs(5), reading);
            assert_eq!(ended.await.unwrap().unwrap(), STOPPED);
        }
    }
}
