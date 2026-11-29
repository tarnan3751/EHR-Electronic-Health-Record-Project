//! What more than one module's tests use: a fake HTTP server on a free local port, an address where nothing listens,
//! and a signed-in sync client. Built for the tests only (main.rs).

use std::io::{BufRead, BufReader, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};

use keyring_core::api::CredentialStoreApi;
use keyring_core::mock;

use crate::sync::Sync;

/// A status for `FakeServer` to close the connection without answering.
pub const HANG_UP: u16 = 0;
/// A status for `FakeServer` to answer 401 saying the sign-in's 12 hours are over, as DesktopTokenHandler does.
pub const SIGN_IN_ENDED: u16 = 1401;
/// A status for `FakeServer` to answer 401 saying an administrator revoked the sign-in, as DesktopTokenHandler does.
pub const REVOKED_STATUS: u16 = 2401;

/// One request as the fake server saw it: the method and path, the Authorization header, then the body.
pub type Request = (String, Option<String>, String);

/// An HTTP server on a free local port that answers each request with `respond`'s status and JSON.
pub struct FakeServer {
    pub url: String,
    requests: Arc<Mutex<Vec<Request>>>,
    /// Each request's Ehr-Last-Save header, if any, in the same order (request.rs).
    last_saves: Arc<Mutex<Vec<Option<String>>>>,
}

impl FakeServer {
    pub fn start(respond: impl Fn(&Request) -> (u16, String) + Send + 'static) -> FakeServer {
        FakeServer::start_with_headers(move |request| {
            let (status, json) = respond(request);
            (status, json, String::new())
        })
    }

    /// start, with headers of `respond`'s own after the status's: header lines, each ending "\r\n".
    pub fn start_with_headers(
        respond: impl Fn(&Request) -> (u16, String, String) + Send + 'static,
    ) -> FakeServer {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let requests = Arc::new(Mutex::new(Vec::new()));
        let seen = Arc::clone(&requests);
        let last_saves = Arc::new(Mutex::new(Vec::new()));
        let seen_last_saves = Arc::clone(&last_saves);
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let stream = stream.unwrap();
                let (request, last_save) = read_request_and_last_save(&stream);
                let (status, json, headers) = respond(&request);
                seen_last_saves.lock().unwrap().push(last_save);
                seen.lock().unwrap().push(request);
                answer(&stream, status, &json, &headers);
            }
        });
        FakeServer {
            url,
            requests,
            last_saves,
        }
    }

    /// A server that answers each connection on its own thread, so that a sign-in is answered while another request
    /// waits: the sign-in at once with `sign_in`, and anything else with `held` (a status and its JSON, as `start`'s),
    /// once it has said so on `heard` and been told to on `go`.
    pub fn start_concurrent(sign_in: serde_json::Value, held: (u16, String)) -> Concurrent {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let (heard_tx, heard) = tokio::sync::mpsc::unbounded_channel();
        let (go, going) = std::sync::mpsc::channel::<()>();
        let going = Arc::new(Mutex::new(going));
        let (sign_in, held) = (sign_in.to_string(), Arc::new(held));
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let (heard, going) = (heard_tx.clone(), Arc::clone(&going));
                let (sign_in, held) = (sign_in.clone(), Arc::clone(&held));
                std::thread::spawn(move || {
                    let stream = stream.unwrap();
                    if read_request(&stream)
                        .0
                        .starts_with("POST /api/desktop/sign-in")
                    {
                        answer(&stream, 200, &sign_in, "");
                    } else {
                        heard.send(()).unwrap();
                        going.lock().unwrap().recv().unwrap();
                        answer(&stream, held.0, &held.1, "");
                    }
                });
            }
        });
        Concurrent { url, heard, go }
    }

    pub fn requests(&self) -> Vec<Request> {
        self.requests.lock().unwrap().clone()
    }

    pub fn last_saves(&self) -> Vec<Option<String>> {
        self.last_saves.lock().unwrap().clone()
    }
}

/// A server from `FakeServer::start_concurrent`: its address, a message on `heard` as each held request arrives, and
/// `go` to answer it.
pub struct Concurrent {
    pub url: String,
    pub heard: tokio::sync::mpsc::UnboundedReceiver<()>,
    pub go: std::sync::mpsc::Sender<()>,
}

/// Writes `status`'s answer with `json` and `headers` (header lines, each ending "\r\n"), or for HANG_UP, nothing.
fn answer(mut stream: &TcpStream, status: u16, json: &str, headers: &str) {
    if status == HANG_UP {
        return;
    }
    let (status, header) = match status {
        SIGN_IN_ENDED => (401, "Ehr-Sign-In: ended\r\n"),
        REVOKED_STATUS => (401, "Ehr-Sign-In: revoked\r\n"),
        _ => (status, ""),
    };
    write!(
        stream,
        "HTTP/1.1 {status} Fake\r\n{header}{headers}Content-Type: application/json\r\nContent-Length: {}\r\n\
         Connection: close\r\n\r\n{json}",
        json.len()
    )
    .unwrap();
}

/// Reads one request from `stream`, as `FakeServer` does.
pub fn read_request(stream: &TcpStream) -> Request {
    read_request_and_last_save(stream).0
}

/// read_request, with the request's Ehr-Last-Save header, if any.
fn read_request_and_last_save(stream: &TcpStream) -> (Request, Option<String>) {
    let mut reader = BufReader::new(stream);
    let mut line = String::new();
    reader.read_line(&mut line).unwrap();
    let mut length = 0;
    let mut authorization = None;
    let mut last_save = None;
    loop {
        let mut header = String::new();
        reader.read_line(&mut header).unwrap();
        if header.trim().is_empty() {
            break;
        }
        if let Some((name, value)) = header.split_once(':') {
            if name.eq_ignore_ascii_case("content-length") {
                length = value.trim().parse().unwrap();
            } else if name.eq_ignore_ascii_case("authorization") {
                authorization = Some(value.trim().to_owned());
            } else if name.eq_ignore_ascii_case("ehr-last-save") {
                last_save = Some(value.trim().to_owned());
            }
        }
    }
    let mut body = vec![0; length];
    reader.read_exact(&mut body).unwrap();
    let method_and_path = line.rsplit_once(' ').unwrap().0.to_owned();
    (
        (
            method_and_path,
            authorization,
            String::from_utf8(body).unwrap(),
        ),
        last_save,
    )
}

/// An address where nothing is listening: one of a few low ports no test binds and nothing serves on a developer's
/// machine or a CI runner, a different one each time so one test can name several. Never a port taken from the system
/// and given back: the tests run side by side, and another test's `FakeServer` can be handed that port the moment it
/// is free (Windows reuses them at once), so that "nothing there" then answers.
pub fn nothing_there() -> String {
    const PORTS: [u16; 6] = [1, 2, 3, 4, 5, 6];
    static NEXT: AtomicUsize = AtomicUsize::new(0);
    let port = PORTS[NEXT.fetch_add(1, Ordering::Relaxed) % PORTS.len()];
    format!("http://127.0.0.1:{port}")
}

/// The account the screens' tests sign in as.
pub const ACCOUNT: &str = "018f0000-0000-7000-8000-0000000000a1";

/// A sync client for `servers`, signed in as ACCOUNT with `roles`, or signed out.
pub fn signed_in(servers: &[&str], roles: Option<&[&str]>) -> Sync {
    let credentials = mock::Store::new().unwrap();
    let entry = credentials
        .build(crate::key::SERVICE, "server-session", None)
        .unwrap();
    if let Some(roles) = roles {
        let session = serde_json::json!({ "token": "the-token", "displayName": "Dr. Example",
            "expiresAt": "2099-01-01T00:00:00Z", "roles": roles,
            "offlineAccess": { "clinicianId": ACCOUNT, "expiresUnixSeconds": 4_102_444_800u64 } });
        entry.set_password(&session.to_string()).unwrap();
    }
    Sync::new(
        servers.iter().map(|server| (*server).to_owned()).collect(),
        entry,
        "0.2.0",
    )
    .unwrap()
}

pub fn clinician(servers: &[&str]) -> Sync {
    signed_in(servers, Some(&["Clinician"]))
}

pub fn admin(servers: &[&str]) -> Sync {
    signed_in(servers, Some(&["Admin"]))
}

/// A lock already opened, as after a sign-in.
pub fn unlocked_lock() -> ehr_desktop::lock::Lock {
    use ehr_desktop::lock::{Lock, Moment};
    let mut lock = Lock::new(
        crate::times(),
        Some(std::time::SystemTime::now()),
        false,
        Moment::now(),
    );
    lock.unlocked(Moment::now());
    lock
}

/// An App with these parts, as the app makes one at start, with nothing else kept.
pub fn test_app(
    store: Result<Mutex<crate::store::Store>, String>,
    sync: Result<Sync, String>,
    lock: ehr_desktop::lock::Lock,
) -> crate::App {
    crate::App {
        store,
        sync,
        status: Mutex::new(crate::Status::default()),
        wake: tokio::sync::Notify::new(),
        lock: Mutex::new(lock),
        notice: Mutex::new(None),
        database: None,
        deleted: Mutex::new(None),
        version: "0.2.0".to_owned(),
        updates: crate::updates::Updates::default(),
    }
}

/// An unlocked App with an empty store, signed in to `sync`.
pub fn unlocked_app(sync: Sync) -> crate::App {
    let store = crate::store::Store::open(std::path::Path::new(":memory:"), &[7; 32]).unwrap();
    test_app(Ok(Mutex::new(store)), Ok(sync), unlocked_lock())
}
