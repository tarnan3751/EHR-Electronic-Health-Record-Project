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

/// The behavior every screen's commands share, tried on the helpers themselves: each screen's module tests its own
/// requests and that its commands use these with its role.
#[cfg(test)]
mod tests {
    use std::sync::Mutex;

    use ehr_desktop::lock::Moment;
    use serde_json::{Value, json};

    use super::*;
    use crate::sync::Ending;
    use crate::test_support::{
        FakeServer, HANG_UP, REVOKED_STATUS, SIGN_IN_ENDED, nothing_there, signed_in, unlocked_app,
    };

    const PATH: &str = "/api/desktop/it";

    /// How a request is made: a read, a write with a body or without, or a recording's bytes.
    #[derive(Clone, Copy, Debug)]
    enum Kind {
        Get,
        Post,
        PostEmpty,
        Bytes,
    }

    const KINDS: [Kind; 4] = [Kind::Get, Kind::Post, Kind::PostEmpty, Kind::Bytes];
    const WRITES: [Kind; 3] = [Kind::Post, Kind::PostEmpty, Kind::Bytes];

    async fn ask(sync: &Sync, role: Role, kind: Kind) -> Result<Value, Failed> {
        match kind {
            Kind::Get => get(sync, role, "load it", PATH).await,
            Kind::Post => post(sync, role, "save it", PATH, Some(&json!({ "a": 1 }))).await,
            Kind::PostEmpty => {
                post(sync, role, "save it", PATH, crate::sync::request::NO_BODY).await
            }
            Kind::Bytes => post_bytes(sync, role, "send it", PATH, "audio/webm", b"bytes").await,
        }
    }

    /// Only a session with the request's role is sent: anyone else is refused here, in the role's words, and signed
    /// out the sign-in takes over; nothing reaches the network. An account with both roles has both.
    #[tokio::test]
    async fn only_a_session_with_the_role_is_sent() {
        let refused = |words: &str| {
            Err(Failed::Refused {
                words: words.to_owned(),
                fields: BTreeMap::new(),
            })
        };
        let both: &[&str] = &["Admin", "Clinician"];
        let cases: [(Role, &[&str], Result<(), Failed>); 9] = [
            (Role::Clinician, &["Clinician"], Ok(())),
            (Role::Clinician, &["Admin"], refused(NOT_CLINICIAN)),
            (Role::Clinician, both, Ok(())),
            (Role::Admin, &["Admin"], Ok(())),
            (Role::Admin, &["Clinician"], refused(NOT_ADMIN)),
            (Role::Admin, both, Ok(())),
            (Role::Staff, &["Clinician"], Ok(())),
            (Role::Staff, &["Admin"], Ok(())),
            (Role::Staff, &[], refused(NOT_STAFF)),
        ];
        for (role, roles, expected) in cases {
            for kind in KINDS {
                let server = FakeServer::start(|_| (200, "{}".to_owned()));
                let sync = signed_in(&[&server.url], Some(roles));
                let sent = ask(&sync, role, kind).await.map(|_| ());
                assert_eq!(sent, expected, "{role:?} {roles:?} {kind:?}");
                assert_eq!(
                    server.requests().len(),
                    usize::from(expected.is_ok()),
                    "{role:?} {roles:?} {kind:?}"
                );

                let older = signed_in(&[&server.url], None);
                let doing = match kind {
                    Kind::Get => "load it",
                    Kind::Bytes => "send it",
                    Kind::Post | Kind::PostEmpty => "save it",
                };
                let sent = server.requests().len();
                assert_eq!(
                    ask(&older, role, kind).await,
                    Err(Failed::Stopped {
                        words: format!("Sign in to {doing}.")
                    }),
                    "signed out: {role:?} {kind:?}"
                );
                assert_eq!(server.requests().len(), sent, "signed out: nothing sent");
            }
        }
    }

    /// Each failure reaches the page as its own kind: no server, an unconfirmed write in the server's words, a refusal
    /// with the form's field messages by field or a Refusal's words, the sign-in's end handed on, and anything else.
    #[tokio::test]
    async fn each_failure_reaches_the_page_as_its_kind() {
        for kind in KINDS {
            let offline = ask(
                &signed_in(&[&nothing_there()], Some(&["Clinician"])),
                Role::Clinician,
                kind,
            )
            .await;
            assert_eq!(
                offline,
                Err(Failed::Unreachable {
                    words: "Offline.".to_owned()
                }),
                "{kind:?}"
            );

            for (status, json, expected) in [
                (
                    400,
                    json!({ "title": "One or more validation errors occurred.", "status": 400,
                        "errors": { "dose": ["Dose is required."], "safetyReason": ["Override reason is required."] } }),
                    Failed::Refused {
                        words: "Dose is required. Override reason is required.".to_owned(),
                        fields: BTreeMap::from([
                            ("dose".to_owned(), vec!["Dose is required.".to_owned()]),
                            (
                                "safetyReason".to_owned(),
                                vec!["Override reason is required.".to_owned()],
                            ),
                        ]),
                    },
                ),
                (
                    409,
                    json!({ "problem": "Not saved. This order is no longer active.", "code": "order-gone" }),
                    Failed::Refused {
                        words: "Not saved. This order is no longer active.".to_owned(),
                        fields: BTreeMap::new(),
                    },
                ),
                (
                    403,
                    json!({ "problem": "Not one of your patients.", "code": "not-on-panel" }),
                    Failed::Refused {
                        words: "Not one of your patients.".to_owned(),
                        fields: BTreeMap::new(),
                    },
                ),
                (
                    404,
                    json!({ "problem": "This draft isn't available." }),
                    Failed::Refused {
                        words: "This draft isn't available.".to_owned(),
                        fields: BTreeMap::new(),
                    },
                ),
                (
                    429,
                    json!({}),
                    Failed::Problem {
                        words: "Try again.".to_owned(),
                    },
                ),
            ] {
                let server = FakeServer::start(move |_| (status, json.to_string()));
                let sync = signed_in(&[&server.url], Some(&["Clinician"]));
                assert_eq!(
                    ask(&sync, Role::Clinician, kind).await,
                    Err(expected),
                    "{status} {kind:?}"
                );
            }

            for (status, ending) in [
                (REVOKED_STATUS, Ending::Revoked),
                (SIGN_IN_ENDED, Ending::SignIn),
            ] {
                let server = FakeServer::start(move |_| (status, "{}".to_owned()));
                let sync = signed_in(&[&server.url], Some(&["Clinician"]));
                assert!(
                    matches!(
                        ask(&sync, Role::Clinician, kind).await,
                        Err(Failed::Stopped { .. })
                    ),
                    "{status} {kind:?}"
                );
                assert_eq!(
                    sync.take_ending(),
                    Some(ending),
                    "{status} {kind:?}: handed on"
                );
            }
        }

        for kind in WRITES {
            let not_saved = FakeServer::start(|_| {
                (
                    503,
                    json!({ "problem": "Not saved. The clinic's server can't be reached." })
                        .to_string(),
                )
            });
            let sync = signed_in(&[&not_saved.url], Some(&["Clinician"]));
            assert_eq!(
                ask(&sync, Role::Clinician, kind).await,
                Err(Failed::Unknown {
                    words: "Not saved. The clinic's server can't be reached.".to_owned()
                }),
                "{kind:?}"
            );
        }
    }

    /// A write that isn't confirmed is sent once: not again to the same server nor to the next. A read passes over a
    /// server that can't answer to the next.
    #[tokio::test]
    async fn a_write_that_isnt_confirmed_is_not_sent_again() {
        let next = FakeServer::start(|_| (200, "{}".to_owned()));
        for status in [503, HANG_UP] {
            let first = FakeServer::start(move |_| (status, "{}".to_owned()));
            let sync = signed_in(&[&first.url, &next.url], Some(&["Clinician"]));
            for kind in WRITES {
                let write = ask(&sync, Role::Clinician, kind).await;
                assert!(
                    matches!(write, Err(Failed::Unknown { .. })),
                    "{status} {kind:?}: {write:?}"
                );
            }
            assert_eq!(first.requests().len(), WRITES.len(), "{status}: each once");
        }
        assert!(next.requests().is_empty(), "never to the next server");

        let down = FakeServer::start(|_| (503, "{}".to_owned()));
        let sync = signed_in(&[&down.url, &next.url], Some(&["Clinician"]));
        assert_eq!(ask(&sync, Role::Clinician, Kind::Get).await, Ok(json!({})));
        assert_eq!(
            (down.requests().len(), next.requests().len()),
            (1, 1),
            "a read goes on to the next server"
        );
    }

    /// An answer that arrives after the window locked, or after the person signed out, gives the page nothing, for a
    /// read and a write alike (the write was made: there is only nothing to draw). Answered while nothing changed, it
    /// does. Under the lock, nothing is asked.
    #[tokio::test]
    async fn an_answer_after_the_lock_or_a_sign_out_gives_the_page_nothing() {
        for kind in KINDS {
            for meanwhile in ["nothing", "the lock", "a sign-out"] {
                let (heard, mut hearing) = tokio::sync::mpsc::unbounded_channel();
                let (go, going) = std::sync::mpsc::channel::<()>();
                let going = Mutex::new(going);
                let server = FakeServer::start(move |_| {
                    heard.send(()).unwrap();
                    going.lock().unwrap().recv().unwrap();
                    (200, "{}".to_owned())
                });
                let app = unlocked_app(signed_in(&[&server.url], Some(&["Clinician"])));
                let meanwhile_happens = async {
                    hearing.recv().await.unwrap();
                    match meanwhile {
                        "the lock" => app.lock().lock_now(Moment::now()),
                        "a sign-out" => app.sync().unwrap().forget_kept().unwrap(),
                        _ => {}
                    }
                    go.send(()).unwrap();
                };
                let (answer, ()) = tokio::join!(
                    answered(&app, |sync| ask(sync, Role::Clinician, kind)),
                    meanwhile_happens
                );

                assert_eq!(server.requests().len(), 1, "{kind:?} {meanwhile}: asked");
                let expected = match meanwhile {
                    "nothing" => Ok(json!({})),
                    "the lock" => Err(Failed::Stopped {
                        words: "Locked.".to_owned(),
                    }),
                    _ => Err(Failed::Stopped {
                        words: SIGNED_OUT.to_owned(),
                    }),
                };
                assert_eq!(answer, expected, "{kind:?} {meanwhile}");

                // Still locked, the next is never asked.
                if meanwhile == "the lock" {
                    let unsent = answered(&app, |sync| ask(sync, Role::Clinician, kind)).await;
                    assert_eq!(unsent, expected, "{kind:?}: refused under the lock");
                    assert_eq!(server.requests().len(), 1, "{kind:?}: nothing more sent");
                }
            }
        }
    }
}
