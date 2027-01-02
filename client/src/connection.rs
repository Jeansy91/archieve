//! The server that the user chose, and their session there. The window never gets to see the session.

use std::{
    fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::Mutex,
    time::Duration,
};

use reqwest::{Client, Method, RequestBuilder, Response, StatusCode, header, redirect};
use serde::{Deserialize, Serialize, de::DeserializeOwned};
use tokio::sync::watch;
use url::Url;

use crate::{downloads::Downloads, remote::CHANGED, unpack::is_device};

const COOKIE: &str = "archieve_session";
/// The longest answer `send_as` takes. A device with 20,000 installed games is about 1 MB.
const LONGEST_ANSWER: usize = 4 * 1024 * 1024;
pub const UNREACHABLE: &str = "Der Server ist nicht erreichbar.";
pub const SIGNED_OUT: &str = "Melde dich erst wieder an.";
pub const NOT_SAVED: &str = "Die Einstellungen lassen sich nicht speichern.";

#[derive(Clone, Default, Serialize, Deserialize)]
struct Saved {
    server: Option<Url>,
    session: Option<String>,
}

#[derive(Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Answer {
    status: u16,
    is_json: bool,
    text: String,
}

pub struct Media {
    pub status: u16,
    pub kind: String,
    /// Which piece it is, if it is not the whole file.
    pub range: Option<String>,
    pub bytes: Vec<u8>,
}

/// One file of the server, for readers that ask for it piece by piece.
#[derive(Clone)]
pub struct Target {
    client: Client,
    url: Url,
    session: Option<String>,
}

impl Target {
    /// Asks for the bytes from `begin` to `end`, both included, as long as the file is the given version.
    /// Fails like `Connection::file`.
    pub async fn range(
        &self,
        begin: u64,
        end: Option<u64>,
        version: &str,
    ) -> Result<Response, Option<String>> {
        let end = end.map(|end| end.to_string()).unwrap_or_default();
        let request = self.client.get(self.url.clone());
        let request = signed(request, self.session.as_deref())
            .header(header::RANGE, format!("bytes={begin}-{end}"))
            .header(header::IF_RANGE, format!("\"{version}\""));
        send(request).await
    }
}

/// Which server, and as whom, at one moment.
#[derive(Clone, PartialEq)]
pub struct Identity {
    pub server: String,
    pub session: Option<String>,
}

pub struct Connection {
    file: PathBuf,
    saved: Mutex<Saved>,
    client: Client,
    changed: watch::Sender<()>,
}

impl Connection {
    pub fn load(file: PathBuf) -> Self {
        // A missing or damaged file only means that the user has to sign in again.
        let saved = fs::read(&file)
            .ok()
            .and_then(|bytes| serde_json::from_slice(&bytes).ok())
            .unwrap_or_default();
        Self {
            file,
            saved: Mutex::new(saved),
            client: client(redirect::Policy::none()),
            changed: watch::channel(()).0,
        }
    }

    pub fn server(&self) -> Option<String> {
        self.current()
            .server
            .map(|url| url.origin().ascii_serialization())
    }

    /// Tells when the server or the session changed.
    pub fn watch(&self) -> watch::Receiver<()> {
        self.changed.subscribe()
    }

    /// None if no server was chosen.
    pub fn identity(&self) -> Option<Identity> {
        let saved = self.current();
        Some(Identity {
            server: saved.server?.origin().ascii_serialization(),
            session: saved.session,
        })
    }

    /// Asks exactly that server with exactly that session, even if another one was chosen
    /// since. Never changes the session. None if the server cannot be reached, or if its
    /// answer is too long.
    pub async fn send_as(
        &self,
        who: &Identity,
        method: Method,
        path: &str,
        body: Option<&serde_json::Value>,
        limit: Duration,
    ) -> Option<(u16, String)> {
        let url = api(&Url::parse(&who.server).ok()?, path)?;
        let request = self.client.request(method, url).timeout(limit);
        let mut request = signed(request, who.session.as_deref());
        if let Some(body) = body {
            request = request.json(body);
        }
        let mut response = request.send().await.ok()?;
        let status = response.status().as_u16();
        let mut text = Vec::new();
        while let Some(chunk) = response.chunk().await.ok()? {
            if text.len() + chunk.len() > LONGEST_ANSWER {
                return None;
            }
            text.extend_from_slice(&chunk);
        }
        Some((status, String::from_utf8_lossy(&text).into_owned()))
    }

    pub async fn connect(&self, address: &str) -> Result<(), String> {
        let candidates = candidates(address).ok_or("Diese Adresse ist ungültig.")?;
        // Follows redirects, for example from HTTP to HTTPS. What counts is where they lead.
        let client = client(redirect::Policy::limited(5));
        let mut answered = false;
        for candidate in candidates {
            let Ok(response) = client
                .get(api(&candidate, "/api/status").expect("a fixed path"))
                .send()
                .await
            else {
                continue;
            };
            answered = true;
            let server = origin(response.url());
            let status = response
                .json::<serde_json::Value>()
                .await
                .unwrap_or_default();
            if status["setupRequired"].is_boolean() {
                if self.current().server.as_ref() == Some(&server) {
                    return Ok(());
                }
                return self.save(Saved {
                    server: Some(server),
                    session: None,
                });
            }
        }
        Err(if answered {
            "Unter dieser Adresse läuft kein Archieve."
        } else {
            "Der Server ist nicht erreichbar. Prüfe die Adresse und ob Archieve läuft."
        }
        .into())
    }

    pub fn disconnect(&self) -> Result<(), String> {
        self.save(Saved::default())
    }

    /// Returns None if the server cannot be reached.
    pub async fn request(
        &self,
        method: &str,
        path: &str,
        body: Option<serde_json::Value>,
    ) -> Option<Answer> {
        let mut request = self.prepare(Method::from_bytes(method.as_bytes()).ok()?, path)?;
        if let Some(body) = body {
            request = request.json(&body);
        }
        let response = request.send().await.ok()?;
        self.keep_session(&response);
        let status = response.status().as_u16();
        let is_json = content_type(&response).contains("json");
        Some(Answer {
            status,
            is_json,
            text: response.text().await.ok()?,
        })
    }

    /// A picture, or a piece of a song or video. `range` is what the window asked for.
    pub async fn media(&self, path: &str, range: Option<&str>) -> Option<Media> {
        let mut request = self.prepare(Method::GET, path)?;
        if let Some(range) = range {
            request = request.header(header::RANGE, piece(range)?);
        }
        let response = request.send().await.ok()?.error_for_status().ok()?;
        let kind = content_type(&response);
        if !["image/", "audio/", "video/"]
            .iter()
            .any(|k| kind.starts_with(k))
        {
            return None;
        }
        Some(Media {
            status: response.status().as_u16(),
            range: response
                .headers()
                .get(header::CONTENT_RANGE)
                .and_then(|v| Some(v.to_str().ok()?.to_owned())),
            kind,
            bytes: response.bytes().await.ok()?.to_vec(),
        })
    }

    pub async fn part(&self, path: &str, begin: u64, end: u64) -> Option<Vec<u8>> {
        let response = self
            .prepare(Method::GET, path)?
            .header(
                header::RANGE,
                format!("bytes={begin}-{}", end.checked_sub(1)?),
            )
            .send()
            .await
            .ok()?;
        // Anything else would be the whole file, or none.
        if response.status() != StatusCode::PARTIAL_CONTENT {
            return None;
        }
        Some(response.bytes().await.ok()?.to_vec())
    }

    /// Saves a file of the server in `folder`, under a name that is still free.
    /// Keeps the speed limit, but does not wait for games: the user just asked for the file.
    pub async fn download(
        &self,
        path: &str,
        folder: &Path,
        name: &str,
        downloads: &Downloads,
    ) -> Result<PathBuf, String> {
        const LOST: &str =
            "Die Datei konnte nicht vollständig geladen werden. Versuche es noch einmal.";
        let mut response = self
            .prepare(Method::GET, path)
            .ok_or(LOST)?
            .send()
            .await
            .and_then(Response::error_for_status)
            .map_err(|_| LOST)?;
        let (target, mut file) = free_file(folder, name).map_err(not_written)?;
        let result = loop {
            match response.chunk().await {
                Ok(Some(bytes)) => {
                    if let Err(e) = file.write_all(&bytes) {
                        break Err(not_written(e));
                    }
                    downloads.spend(bytes.len()).await;
                }
                Ok(None) => break Ok(()),
                Err(_) => break Err(LOST.into()),
            }
        };
        drop(file);
        if let Err(e) = result {
            // Half a file would look like a whole one.
            let _ = fs::remove_file(&target);
            return Err(e);
        }
        Ok(target)
    }

    /// Reads an answer of the API. The text of an error is meant for the user.
    pub async fn read<T: DeserializeOwned>(&self, path: &str) -> Result<T, String> {
        let answer = self.request("GET", path, None).await.ok_or(UNREACHABLE)?;
        if answer.status != 200 {
            return Err(problem(answer.status, &answer.text));
        }
        serde_json::from_str(&answer.text).map_err(|_| UNREACHABLE.into())
    }

    /// Asks for a file from `begin` on. If it is no longer the given version, it comes from the start.
    /// Fails with None if the server cannot be reached, and otherwise with a text for the user.
    ///
    /// With `compress`, the server is asked to send the rest of the file compressed. An older
    /// server ignores that and answers as without it.
    pub async fn file(
        &self,
        path: &str,
        begin: u64,
        version: &str,
        compress: bool,
    ) -> Result<Response, Option<String>> {
        let tag = format!("\"{version}\"");
        let mut request = if compress {
            let path = format!("{path}&compress=zstd&from={begin}");
            let request = self.prepare(Method::GET, &path).ok_or(None)?;
            request.header(header::IF_MATCH, &tag)
        } else {
            self.prepare(Method::GET, path).ok_or(None)?
        };
        if begin > 0 {
            request = request
                .header(header::RANGE, format!("bytes={begin}-"))
                .header(header::IF_RANGE, tag);
        }
        send(request).await
    }

    /// None if no server was chosen or the path is not one of its API.
    pub fn target(&self, path: &str) -> Option<Target> {
        let saved = self.current();
        Some(Target {
            client: self.client.clone(),
            url: api(&saved.server?, path)?,
            session: saved.session,
        })
    }

    fn prepare(&self, method: Method, path: &str) -> Option<RequestBuilder> {
        let saved = self.current();
        let request = self.client.request(method, api(&saved.server?, path)?);
        Some(signed(request, saved.session.as_deref()))
    }

    /// The server hands out the session as a cookie, and takes it back with an empty one.
    fn keep_session(&self, response: &Response) {
        let Some(session) = response
            .headers()
            .get_all(header::SET_COOKIE)
            .iter()
            .filter_map(|value| {
                value
                    .to_str()
                    .ok()?
                    .split(';')
                    .next()?
                    .trim()
                    .split_once('=')
            })
            .find_map(|(name, value)| (name == COOKIE).then(|| value.to_owned()))
        else {
            return;
        };
        let mut saved = self.current();
        saved.session = (!session.is_empty()).then_some(session);
        // If saving fails, the user stays signed in until the app is closed.
        let _ = self.save(saved);
    }

    fn current(&self) -> Saved {
        self.saved.lock().unwrap().clone()
    }

    fn save(&self, next: Saved) -> Result<(), String> {
        let previous = std::mem::replace(&mut *self.saved.lock().unwrap(), next.clone());
        if previous.server != next.server || previous.session != next.session {
            self.changed.send_replace(());
        }
        write_json(&self.file, &next).map_err(|_| NOT_SAVED.into())
    }
}

fn signed(request: RequestBuilder, session: Option<&str>) -> RequestBuilder {
    match session {
        Some(session) => request.bearer_auth(session),
        None => request,
    }
}

/// Fails with None if it is worth another try, and otherwise with a text for the user.
async fn send(request: RequestBuilder) -> Result<Response, Option<String>> {
    let response = request.send().await.map_err(|_| None)?;
    let status = response.status();
    if status.is_success() {
        return Ok(response);
    }
    // The server, or what stands in front of it, may be back soon.
    if status.is_server_error() {
        return Err(None);
    }
    // The answer to "If-Match".
    if status == StatusCode::PRECONDITION_FAILED {
        return Err(Some(CHANGED.into()));
    }
    let text = response.text().await.unwrap_or_default();
    Err(Some(problem(status.as_u16(), &text)))
}

/// The user alone can read the file.
pub fn write_json(file: &Path, content: &impl Serialize) -> io::Result<()> {
    if let Some(folder) = file.parent() {
        fs::create_dir_all(folder)?;
    }
    // Written next to it first, so that a crash never leaves half a file.
    let draft = file.with_extension("tmp");
    let mut options = fs::OpenOptions::new();
    options.write(true).create(true).truncate(true);
    // On Windows, the folder already belongs to the user alone.
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o600);
    serde_json::to_writer(options.open(&draft)?, content)?;
    fs::rename(draft, file)
}

/// The server explains what went wrong, unless it does not know itself.
pub fn problem(status: u16, text: &str) -> String {
    if status == 401 {
        return SIGNED_OUT.into();
    }
    serde_json::from_str::<serde_json::Value>(text)
        .ok()
        .filter(|_| status < 500)
        .and_then(|p| Some(p["detail"].as_str()?.to_owned()))
        .unwrap_or_else(|| "Das hat nicht geklappt. Bitte versuche es noch einmal.".into())
}

fn client(redirects: redirect::Policy) -> Client {
    Client::builder()
        .redirect(redirects)
        .connect_timeout(Duration::from_secs(10))
        .read_timeout(Duration::from_secs(60))
        .build()
        .expect("the settings are valid")
}

/// Limits an open request such as "bytes=0-". The window fetches the next piece when it needs it,
/// while a whole video would first have to fit into the memory.
fn piece(range: &str) -> Option<String> {
    const LARGEST: u64 = 4 << 20;
    let (begin, end) = range.strip_prefix("bytes=")?.split_once('-')?;
    let begin: u64 = begin.parse().ok()?;
    let last = begin.checked_add(LARGEST - 1)?;
    let end = match end {
        "" => last,
        _ => end.parse::<u64>().ok()?.min(last),
    };
    Some(format!("bytes={begin}-{end}"))
}

fn not_written(error: io::Error) -> String {
    format!("Die Datei lässt sich nicht in deinem Ordner für Downloads speichern: {error}")
}

/// Creates "name.pdf", or "name (2).pdf" if there is one already.
fn free_file(folder: &Path, name: &str) -> io::Result<(PathBuf, fs::File)> {
    let name = file_name(name);
    let name = name.as_str();
    let (stem, ending) = match name.rsplit_once('.') {
        Some((stem, ending)) => (stem, format!(".{ending}")),
        None if name.is_empty() => ("Download", String::new()),
        None => (name, String::new()),
    };
    fs::create_dir_all(folder)?;
    let mut count = 1;
    loop {
        let path = folder.join(match count {
            1 => format!("{stem}{ending}"),
            _ => format!("{stem} ({count}){ending}"),
        });
        match fs::File::create_new(&path) {
            Ok(file) => return Ok((path, file)),
            Err(e) if e.kind() == io::ErrorKind::AlreadyExists => count += 1,
            Err(e) => return Err(e),
        }
    }
}

/// A name that every system allows. It comes from the server, whose system may allow more than this one.
pub fn file_name(name: &str) -> String {
    let name: String = name
        .chars()
        .map(|c| {
            if c.is_control() || r#"<>:"/\|?*"#.contains(c) {
                '_'
            } else {
                c
            }
        })
        .collect();
    let mut name = name.trim_matches(['.', ' ']).to_owned();
    if is_device(&name) {
        name.insert(name.find('.').unwrap_or(name.len()), '_');
    }
    name
}

fn content_type(response: &Response) -> String {
    let value = response.headers().get(header::CONTENT_TYPE);
    value
        .and_then(|v| v.to_str().ok())
        .unwrap_or_default()
        .to_owned()
}

/// The addresses to try. Without "http://" or "https://", the safe one comes first.
fn candidates(address: &str) -> Option<Vec<Url>> {
    let address = address.trim();
    let urls = if address.contains("://") {
        vec![Url::parse(address).ok()?]
    } else {
        vec![
            Url::parse(&format!("https://{address}")).ok()?,
            Url::parse(&format!("http://{address}")).ok()?,
        ]
    };
    let valid = |url: &Url| {
        matches!(url.scheme(), "http" | "https") && url.has_host() && url.username().is_empty()
    };
    urls.iter()
        .all(valid)
        .then(|| urls.iter().map(origin).collect())
}

fn origin(url: &Url) -> Url {
    Url::parse(&url.origin().ascii_serialization()).expect("an origin is an address")
}

/// Only the server's API is reachable, whatever the window asks for.
fn api(server: &Url, path: &str) -> Option<Url> {
    let url = path
        .starts_with("/api/")
        .then(|| server.join(path).ok())??;
    (url.origin() == server.origin() && url.path().starts_with("/api/")).then_some(url)
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::sync::{
        Arc,
        atomic::{AtomicU32, Ordering},
    };
    use tokio::{
        io::{AsyncReadExt, AsyncWriteExt},
        net::TcpListener,
    };

    fn file() -> PathBuf {
        static COUNT: AtomicU32 = AtomicU32::new(0);
        let name = format!(
            "archieve-{}-{}",
            std::process::id(),
            COUNT.fetch_add(1, Ordering::Relaxed)
        );
        std::env::temp_dir().join(name).join("connection.json")
    }

    /// A server that gives each request to `answer` and sends back what it returns.
    pub async fn serve<T: Into<Vec<u8>>>(
        answer: impl Fn(&str) -> T + Send + Sync + 'static,
    ) -> String {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap().to_string();
        let answer = Arc::new(answer);
        tokio::spawn(async move {
            while let Ok((mut stream, _)) = listener.accept().await {
                let answer = answer.clone();
                tokio::spawn(async move {
                    let mut buffer = vec![0; 4096];
                    let mut length = stream.read(&mut buffer).await.unwrap_or(0);
                    while length < buffer.len() && !complete(&buffer[..length]) {
                        match stream.read(&mut buffer[length..]).await {
                            Ok(0) | Err(_) => break,
                            Ok(more) => length += more,
                        }
                    }
                    let bytes = answer(&String::from_utf8_lossy(&buffer[..length])).into();
                    let _ = stream.write_all(&bytes).await;
                });
            }
        });
        address
    }

    /// Whether the body that the headers announce has arrived.
    fn complete(request: &[u8]) -> bool {
        let text = String::from_utf8_lossy(request);
        // Anything else, such as the start of TLS, is answered as it is.
        let Some((head, body)) = text.split_once("\r\n\r\n") else {
            return true;
        };
        let head = head.to_lowercase();
        let announced = head
            .lines()
            .find_map(|l| l.strip_prefix("content-length: "));
        body.len() >= announced.and_then(|l| l.parse().ok()).unwrap_or(0)
    }

    fn json(headers: &str, body: &str) -> String {
        format!(
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n{headers}Content-Length: {}\r\nConnection: close\r\n\r\n{body}",
            body.len()
        )
    }

    #[test]
    fn addresses_are_completed() {
        let tried = |address| {
            candidates(address).map(|urls| urls.iter().map(Url::to_string).collect::<Vec<_>>())
        };
        assert_eq!(
            tried(" nas:8080 ").unwrap(),
            ["https://nas:8080/", "http://nas:8080/"]
        );
        assert_eq!(
            tried("https://spiele.example.de/anmelden?x=1").unwrap(),
            ["https://spiele.example.de/"]
        );
        for wrong in [
            "",
            "ftp://nas",
            "http://",
            "https://jens:geheim@nas",
            "file:///etc",
        ] {
            assert_eq!(tried(wrong), None, "{wrong}");
        }
    }

    #[test]
    fn nothing_but_the_api_is_reachable() {
        let server = Url::parse("http://nas:8080").unwrap();
        assert_eq!(
            api(&server, "/api/games/1?v=2").unwrap().as_str(),
            "http://nas:8080/api/games/1?v=2"
        );
        for wrong in [
            "",
            "//boese.de/api/",
            "http://boese.de/api/",
            "/api/../konto",
            "/api/%2e%2e/konto",
            "/konto",
        ] {
            assert_eq!(api(&server, wrong), None, "{wrong}");
        }
    }

    #[test]
    fn file_names_work_everywhere() {
        for (name, expected) in [
            ("CON", "CON_"),
            ("nul.txt", "nul_.txt"),
            (" com1. ", "com1_"),
            ("Lpt3.tar.gz", "Lpt3_.tar.gz"),
            ("Spiel. . ", "Spiel"),
            ("...", ""),
            ("Konsole", "Konsole"),
        ] {
            assert_eq!(file_name(name), expected, "{name:?}");
        }
    }

    #[test]
    fn only_pieces_are_fetched() {
        assert_eq!(piece("bytes=0-").unwrap(), "bytes=0-4194303");
        assert_eq!(piece("bytes=10-99999999").unwrap(), "bytes=10-4194313");
        assert_eq!(piece("bytes=10-19").unwrap(), "bytes=10-19");
        for wrong in ["", "bytes=-5", "bytes=a-b", "bytes=18446744073709551615-"] {
            assert_eq!(piece(wrong), None, "{wrong}");
        }
    }

    #[tokio::test]
    async fn downloads_never_replace_or_leave_their_folder() {
        let address = serve(|request| match request.split(' ').nth(1).unwrap() {
            "/api/status" => json("", r#"{"setupRequired":false}"#),
            "/api/half" => "HTTP/1.1 200 OK\r\nContent-Length: 9\r\n\r\nhalf".into(),
            _ => json("", "whole"),
        })
        .await;
        let file = file();
        let folder = file.parent().unwrap().join("Downloads");
        let connection = Connection::load(file.clone());
        connection.connect(&address).await.unwrap();
        let downloads = Downloads::load(file.parent().unwrap());
        // A running game does not hold up what the user asks for.
        downloads.set_running(true);

        for (name, expected) in [
            ("Karte.pdf", "Karte.pdf"),
            ("Karte.pdf", "Karte (2).pdf"),
            ("../a:b?.pdf", "_a_b_.pdf"),
            ("..", "Download"),
        ] {
            let saved = connection
                .download("/api/whole", &folder, name, &downloads)
                .await
                .unwrap();
            assert_eq!(saved, folder.join(expected));
            assert_eq!(fs::read_to_string(saved).unwrap(), "whole");
        }
        assert!(
            connection
                .download("/api/half", &folder, "halb.pdf", &downloads)
                .await
                .is_err()
        );
        assert!(!folder.join("halb.pdf").exists());
    }

    #[tokio::test]
    async fn the_session_is_kept_until_the_user_signs_out() {
        let address = serve(|request| {
            let signed_in = request
                .to_lowercase()
                .contains("authorization: bearer geheim");
            match request.split(' ').nth(1).unwrap() {
                "/api/login" => json(
                    "Set-Cookie: archieve_session=geheim; path=/; httponly\r\n",
                    "{}",
                ),
                "/api/logout" => json(
                    "Set-Cookie: archieve_session=; expires=Thu, 01 Jan 1970 00:00:00 GMT\r\n",
                    "{}",
                ),
                _ => json(
                    "",
                    &format!(r#"{{"setupRequired":false,"signedIn":{signed_in}}}"#),
                ),
            }
        })
        .await;
        let file = file();
        let connection = Connection::load(file.clone());
        connection.connect(&address).await.unwrap();
        assert_eq!(connection.server().unwrap(), format!("http://{address}"));

        connection
            .request(
                "POST",
                "/api/login",
                Some(serde_json::json!({ "name": "Jens" })),
            )
            .await
            .unwrap();
        // Also after a restart, and after connecting to the same server again.
        let connection = Connection::load(file.clone());
        connection.connect(&address).await.unwrap();
        assert!(
            connection
                .request("GET", "/api/status", None)
                .await
                .unwrap()
                .text
                .contains(r#""signedIn":true"#)
        );

        connection
            .request("POST", "/api/logout", None)
            .await
            .unwrap();
        assert!(
            connection
                .request("GET", "/api/status", None)
                .await
                .unwrap()
                .text
                .contains(r#""signedIn":false"#)
        );
        assert!(!fs::read_to_string(&file).unwrap().contains("geheim"));
    }

    #[tokio::test]
    async fn other_websites_and_silence_are_told_apart() {
        let connection = Connection::load(file());
        let other = serve(|_| json("", r#"{"hallo":1}"#)).await;
        assert!(
            connection
                .connect(&other)
                .await
                .unwrap_err()
                .contains("kein Archieve")
        );
        let free = TcpListener::bind("127.0.0.1:0")
            .await
            .unwrap()
            .local_addr()
            .unwrap()
            .to_string();
        assert!(
            connection
                .connect(&free)
                .await
                .unwrap_err()
                .contains("nicht erreichbar")
        );
        assert_eq!(connection.server(), None);
        assert_eq!(connection.request("GET", "/api/status", None).await, None);
    }

    #[tokio::test]
    async fn a_redirect_decides_which_server_is_meant() {
        let target = serve(|_| json("", r#"{"setupRequired":false}"#)).await;
        let location = format!("http://{target}/api/status");
        let first = serve(move |_| format!("HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")).await;
        let connection = Connection::load(file());
        connection.connect(&first).await.unwrap();
        assert_eq!(connection.server().unwrap(), format!("http://{target}"));
    }
}
