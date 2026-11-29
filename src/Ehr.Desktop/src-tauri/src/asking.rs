//! What the native screens' commands share (admin.rs, and each clinician screen's module): how a request a person
//! asked for on a screen is made and how it can fail, so every screen treats the lock, the sign-in and a write the same
//! way. The server decides what the person may do, and records it; the checks here only keep the page from being
//! handed what it shouldn't draw.
//!
//! - Only a session with the screen's role is sent (`Role`): signed out, the sign-in takes over; anyone else is refused
//!   here, without a request.
//! - A read is `get`; a write is `post`, sent at most once (Sync::post) and never again from here. When a write isn't
//!   confirmed (`Failed::Unknown`), the screen reloads, so the person sees whether it was applied.
//! - An answer reaches the page only if the window is still unlocked when it arrives (`answered`) and the session is
//!   still the one that asked (`for_the_same_session`): after the lock, a sign-out or another sign-in, nothing does.
//!   For a write, the write happened; there is only nothing to draw.
//! - A command runs its request through `asked!`, which afterwards hands a sign-in the server ended to the lock and
//!   an update the server asked for to the update check (App::after_request).

use std::collections::BTreeMap;
use std::future::Future;

use serde::Serialize;
use serde::de::DeserializeOwned;

use crate::App;
use crate::sync::Sync;
use crate::sync::request::Failure;

/// What a command answers for a session that isn't an administrator's, or a clinician's, without asking the server.
pub const NOT_ADMIN: &str = "Only an administrator can do this.";
pub const NOT_CLINICIAN: &str = "Only a clinician can do this.";
pub const NOT_STAFF: &str = "Only a clinician or an administrator can do this.";

/// What an answer gives the page when the person who asked signed out, or the sign-in changed, while it was on its way.
pub const SIGNED_OUT: &str = "Signed out.";

/// How a request didn't happen, for the page (frontend/js/dom.js), by `kind`.
#[derive(Serialize, Debug, PartialEq)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub enum Failed {
    /// No server answered, and nothing happened: the screen says it needs a server, with "Try again".
    Unreachable { words: String },
    /// A write was sent and not confirmed: the screen shows the words as a warning and reloads, so the person sees
    /// whether it was applied. Never sent again unprompted.
    Unknown { words: String },
    /// The server refused it in its words, shown in the danger notice; a form's field messages beside their fields.
    Refused {
        words: String,
        fields: BTreeMap<String, Vec<String>>,
    },
    /// Locked, signed out, or the sign-in over: nothing to draw, since the lock and the sign-in take over.
    Stopped { words: String },
    /// Anything else, in words for the person.
    Problem { words: String },
}

impl From<Failure> for Failed {
    fn from(failure: Failure) -> Failed {
        match failure {
            Failure::Unreachable(words) => Failed::Unreachable { words },
            Failure::Unknown(words) => Failed::Unknown { words },
            Failure::Refused {
                problem, fields, ..
            } => Failed::Refused {
                words: problem,
                fields,
            },
            Failure::Stopped(words) => Failed::Stopped { words },
            Failure::Problem(words) => Failed::Problem { words },
        }
    }
}

/// Whose screens a request is for: the session must have that role to be sent.
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Role {
    Clinician,
    Admin,
    /// Either: a request about the account's own work, such as the inbox's count.
    Staff,
}

/// Only a session with the role is sent: signed out, the sign-in takes over; anyone else is refused here.
pub(crate) fn has(sync: &Sync, role: Role, doing: &str) -> Result<(), Failed> {
    if sync.account().is_none() {
        return Err(Failed::Stopped {
            words: format!("Sign in to {doing}."),
        });
    }
    let (allowed, words) = match role {
        Role::Clinician => (sync.is_clinician(), NOT_CLINICIAN),
        Role::Admin => (sync.is_admin(), NOT_ADMIN),
        Role::Staff => (sync.is_clinician() || sync.is_admin(), NOT_STAFF),
    };
    if !allowed {
        return Err(Failed::Refused {
            words: words.to_owned(),
            fields: BTreeMap::new(),
        });
    }
    Ok(())
}

/// `path` with a query of the pairs that have a value, each encoded and sent as given (an empty one too).
pub fn with_query(path: &str, pairs: &[(&str, Option<&str>)]) -> String {
    let mut url = reqwest::Url::parse("http://query.invalid/").expect("a valid URL");
    url.query_pairs_mut().extend_pairs(
        pairs
            .iter()
            .filter_map(|(name, value)| Some((name, (*value)?))),
    );
    match url.query() {
        Some(query) if !query.is_empty() => format!("{path}?{query}"),
        _ => path.to_owned(),
    }
}

/// A typed value for a query: trimmed, and none when that leaves nothing.
pub fn given(value: Option<&str>) -> Option<&str> {
    value.map(str::trim).filter(|value| !value.is_empty())
}

/// A query's flag: "true" when set, left out when not.
pub const fn flag(set: bool) -> Option<&'static str> {
    if set { Some("true") } else { None }
}

/// A read, for a session with `role`, of `path` (from the server's root: "/api/desktop/…").
pub async fn get<T: DeserializeOwned>(
    sync: &Sync,
    role: Role,
    doing: &str,
    path: &str,
) -> Result<T, Failed> {
    has(sync, role, doing)?;
    let answered = sync.get(doing, path).await?;
    for_the_same_session(sync, answered.token, answered.value)
}

/// An answer only for the session that asked: after a sign-out, or another sign-in, nothing reaches the page. For a
/// write, the write happened; there is only nothing to draw.
fn for_the_same_session<T>(sync: &Sync, token: String, value: T) -> Result<T, Failed> {
    if sync.still_signed_in_with(&token) {
        Ok(value)
    } else {
        Err(Failed::Stopped {
            words: SIGNED_OUT.to_owned(),
        })
    }
}

/// A write, for a session with `role`: sent at most once (Sync::post), and never again from here.
pub async fn post<B: Serialize, T: DeserializeOwned>(
    sync: &Sync,
    role: Role,
    doing: &str,
    path: &str,
    body: Option<&B>,
) -> Result<T, Failed> {
    has(sync, role, doing)?;
    let answered = sync.post(doing, path, body).await?;
    for_the_same_session(sync, answered.token, answered.value)
}

/// A write of raw bytes in `media_type` (a recording's chunk), for a session with `role`: sent at most once.
pub async fn post_bytes<T: DeserializeOwned>(
    sync: &Sync,
    role: Role,
    doing: &str,
    path: &str,
    media_type: &str,
    body: &[u8],
) -> Result<T, Failed> {
    has(sync, role, doing)?;
    let answered = sync.post_bytes(doing, path, media_type, body).await?;
    for_the_same_session(sync, answered.token, answered.value)
}

/// Makes `request` while the window is unlocked, and gives its answer only if the window is still unlocked when it
/// arrives: under the lock nothing reaches the page (the session check is the request's, for_the_same_session).
pub async fn answered<'a, T, F: Future<Output = Result<T, Failed>>>(
    app: &'a App,
    request: impl FnOnce(&'a Sync) -> F,
) -> Result<T, Failed> {
    app.unlocked().map_err(|words| Failed::Stopped { words })?;
    let sync = app.sync().map_err(|words| Failed::Problem { words })?;
    let answer = request(sync).await;
    app.unlocked().map_err(|words| Failed::Stopped { words })?;
    answer
}

/// Runs a request for a command, as the module's comment says, then hands what it heard to the rest of the app:
/// `asked!(app, handle, |sync| staff(sync))`, in a `#[tauri::command] async fn` with `app: State<'_, App>` and
/// `handle: AppHandle`.
macro_rules! asked {
    ($app:expr, $handle:expr, |$sync:ident| $request:expr) => {{
        let answer = $crate::asking::answered(&$app, |$sync| $request).await;
        $app.after_request(&$handle);
        answer
    }};
}
pub(crate) use asked;
