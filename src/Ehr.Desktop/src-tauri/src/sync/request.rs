//! The requests a person asks for: one authorised request to the server that answers, saying precisely how it went,
//! for the native screens to share (docs/development.md). The background round (sync.rs) never makes them.
//!
//! A request carries what every desktop request carries: the session's token and the app's version (sync.rs). It goes
//! to the server that last answered first, then to the others in their built-in order, so that off-site it doesn't wait
//! out the connect timeout of the clinic's server each time. A 401 and a 426 take the paths they take for every other
//! request (Sync::heard, update_required): a native screen is no way to miss a revocation. A session the server ended
//! sends nothing: its token is kept only for the round's probe (sync.rs).
//!
//! How far it goes down the list depends on whether sending it twice could do something twice. A write (`post`) goes to
//! the next server only when it never left: no connection was made to the one before (a refused connection, no such
//! host, an untrusted certificate, or the 3-second connect timeout, all of which reqwest reports as a connect error,
//! before a byte of the request is written). Once a server has been sent it, whatever comes back is the answer: a 5xx,
//! a hang-up or no answer in time is `Unknown`, since the clinic's server may have applied it, directly or forwarded by
//! the cloud app, before the answer was lost. A read (`get`, and `post_repeatable` for a POST that only reads) passes
//! over a server that can't be reached or answers 5xx (the cloud app answers 503 while it can't reach the clinic's
//! server), as the lock's unlock does.
//!
//! The lock is the commands' to check (`app.unlocked()`, main.rs), as for everything else they do: nothing here knows
//! whether the window is locked.

use std::collections::BTreeMap;
use std::sync::PoisonError;
use std::sync::atomic::Ordering;

use reqwest::{RequestBuilder, Response, StatusCode};
use serde::Serialize;
use serde::de::DeserializeOwned;

use super::{Ending, Sync, couldnt_connect, ending, ending_words, reason, refusal};
use crate::api::{CopyOf, Refusal, ValidationProblem};

/// How a request a person asked for didn't happen, and what the caller may assume of it.
#[derive(Debug, PartialEq)]
pub enum Failure {
    /// No server could be reached, or for a read every one that answered answered 5xx: nothing happened on any server.
    /// The caller shows its stored copy, or says it needs a server; trying again later is safe. The words say which
    /// servers couldn't be reached and why, or what the first that answered 5xx answered.
    Unreachable(String),
    /// A write was sent, and the server didn't confirm it: a 5xx, a hang-up, or no answer in time. It may or may not
    /// have been applied, so the caller must not send it again unprompted; the person checks first. The words are the
    /// server's when its 5xx gave any (the cloud app's "Not saved. The clinic's server can't be reached."), or say to
    /// check.
    Unknown(String),
    /// The server refused this request for a reason of its own (400, 403, 404 or 409), and did nothing: `problem` is the
    /// words to show, a `Refusal`'s, or a ValidationProblem's field messages together, or else the status; `fields` is
    /// each field's messages, when the server sent them by field; `copy`, the copy that refused, when the body named
    /// one beside `problem`, as the patients API's refusal of a chart does (none from anything else).
    Refused {
        status: u16,
        problem: String,
        fields: BTreeMap<String, Vec<String>>,
        copy: Option<CopyOf>,
    },
    /// Signed out, the sign-in over (its 12 hours ended, revoked, or the session ended) or this build too old (426):
    /// nothing happened, and it is already handed to the lock, the remote wipe or the update check, as for the sync
    /// requests. The caller just stops.
    Stopped(String),
    /// Anything else, in words for the person: a status other than those above, or a success whose body wasn't
    /// understood (for a write, answered as done, but its result can't be shown).
    Problem(String),
}

impl From<Failure> for String {
    fn from(failure: Failure) -> String {
        match failure {
            Failure::Unreachable(words)
            | Failure::Unknown(words)
            | Failure::Refused { problem: words, .. }
            | Failure::Stopped(words)
            | Failure::Problem(words) => words,
        }
    }
}

/// What a request a person asked for brought back: `value`; `token`, the session's token the request was made with, so
/// that a caller checks the same person is still signed in before it stores anything (`with_clinician(Some(&token),
/// …)`, as main.rs's download_panel does); and `server`, which answered.
#[derive(Debug)]
pub struct Answered<T> {
    pub value: T,
    pub token: String,
    #[cfg_attr(
        not(test),
        expect(dead_code, reason = "no native screen says which server answered yet")
    )]
    pub server: String,
    /// The copy the response's headers named (`Ehr-Copy-Site`, and `Ehr-Copy-Position` when sent), as the
    /// offline-panel download's do from a server new enough; none when they named no site.
    pub copy: Option<CopyOf>,
}

const COPY_SITE: &str = "ehr-copy-site";
const COPY_POSITION: &str = "ehr-copy-position";

/// The copy a response's headers name: its site, and its position when sent.
fn named_copy(response: &Response) -> Option<CopyOf> {
    let header = |name: &str| {
        response
            .headers()
            .get(name)
            .and_then(|value| value.to_str().ok())
            .map(str::to_owned)
    };
    Some(CopyOf {
        site: header(COPY_SITE)?,
        watermark: String::new(),
        position: header(COPY_POSITION),
    })
}

/// A POST with no body, as the offline-panel download is.
pub const NO_BODY: Option<&()> = None;

/// Whether a request may go on to another server once one has been sent it.
#[derive(Clone, Copy, PartialEq)]
enum Sent {
    /// A write: once sent, its answer, whatever it is, stands.
    Once,
    /// A read: a server that answers 5xx, or loses the answer, is passed over.
    Repeatable,
}

impl Sync {
    /// GETs `path_and_query` from the server that answers, passing over one that can't be reached or answers 5xx.
    /// `doing` says what for, in the words of a failure: "download charts" makes "Couldn't download charts. …" and
    /// "Sign in again to download charts.". For a request a person asked for, never from the background round; the
    /// command checks the lock first.
    pub async fn get<T: DeserializeOwned>(
        &self,
        doing: &str,
        path_and_query: &str,
    ) -> Result<Answered<T>, Failure> {
        self.request(doing, Sent::Repeatable, |server| {
            self.http.get(format!("{server}{path_and_query}"))
        })
        .await
    }

    /// A write: POSTs `body` as JSON, or nothing (NO_BODY), to `path`, and it happens at most once. It goes to the next
    /// server only when the one before couldn't be connected to; once a server has been sent it, that server's answer
    /// stands, and a 5xx, a hang-up or no answer in time is `Unknown`. Otherwise as `get`.
    pub async fn post<B: Serialize, T: DeserializeOwned>(
        &self,
        doing: &str,
        path: &str,
        body: Option<&B>,
    ) -> Result<Answered<T>, Failure> {
        self.request(doing, Sent::Once, |server| post(self, server, path, body))
            .await
    }

    /// A write of raw bytes in `media_type`, such as a chunk of a recording: as `post`, it happens at most once.
    pub async fn post_bytes<T: DeserializeOwned>(
        &self,
        doing: &str,
        path: &str,
        media_type: &str,
        body: &[u8],
    ) -> Result<Answered<T>, Failure> {
        self.request(doing, Sent::Once, |server| {
            self.http
                .post(format!("{server}{path}"))
                .header(reqwest::header::CONTENT_TYPE, media_type)
                .body(body.to_vec())
        })
        .await
    }

    /// A POST that only reads, and so is safe to send twice: passed over to the next server after a 5xx or a lost
    /// answer, as `get` is. It exists because the server makes some reads POSTs so that the cloud app forwards them to
    /// the clinic's server, where the chart reads are audited: the offline-panel download is one. Never for a write:
    /// that's `post`.
    pub async fn post_repeatable<B: Serialize, T: DeserializeOwned>(
        &self,
        doing: &str,
        path: &str,
        body: Option<&B>,
    ) -> Result<Answered<T>, Failure> {
        self.request(doing, Sent::Repeatable, |server| {
            post(self, server, path, body)
        })
        .await
    }

    /// Sends what `to` makes for each server in answering order, with the token, as `sent` allows.
    async fn request<T: DeserializeOwned>(
        &self,
        doing: &str,
        sent: Sent,
        to: impl Fn(&str) -> RequestBuilder,
    ) -> Result<Answered<T>, Failure> {
        // A session the server ended sends nothing here, whatever the caller checked: its token is kept only for the
        // round's probe to hear a later revocation with (sync.rs), and a request a person asked for would be refused.
        let token = match self.session().as_ref() {
            None => return Err(Failure::Stopped(format!("Sign in to {doing}."))),
            Some(session) if session.ended => {
                return Err(Failure::Stopped(ending_words(Ending::Session, doing)));
            }
            Some(session) => session.token.clone(),
        };
        let mut unreachable = Vec::new();
        let mut cant_answer = None;
        for server in self.answering_order() {
            let response = match to(&server).bearer_auth(&token).send().await {
                Ok(response) => response,
                // A write sent, or perhaps sent: the connection was made, and the answer lost.
                Err(error) if sent == Sent::Once && !error.is_connect() => {
                    return Err(Failure::Unknown(unconfirmed(doing)));
                }
                Err(error) => {
                    unreachable.push(format!("{server} ({})", reason(&error)));
                    continue;
                }
            };
            let status = response.status();
            if status.is_server_error() {
                if sent == Sent::Once {
                    let words = server_words(response).await;
                    return Err(Failure::Unknown(
                        words.unwrap_or_else(|| unconfirmed(doing)),
                    ));
                }
                cant_answer.get_or_insert_with(|| {
                    format!("Couldn't {doing}. The server answered {status}.")
                });
                continue;
            }
            self.answered_by(&server);
            let copy = named_copy(&response);
            let value = self.read(doing, sent, &token, response).await?;
            return Ok(Answered {
                value,
                token,
                server,
                copy,
            });
        }
        Err(Failure::Unreachable(
            cant_answer.unwrap_or_else(|| couldnt_connect(&unreachable)),
        ))
    }

    /// The servers, the one that last answered first, then the others in their built-in order.
    fn answering_order(&self) -> Vec<String> {
        let last = self
            .last_answered
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .clone();
        let mut servers = self.servers.clone();
        if let Some(at) = last.and_then(|last| servers.iter().position(|server| *server == last)) {
            let first = servers.remove(at);
            servers.insert(0, first);
        }
        servers
    }

    /// What a server's answer, other than a 5xx, to a request with `token` says.
    async fn read<T: DeserializeOwned>(
        &self,
        doing: &str,
        sent: Sent,
        token: &str,
        response: Response,
    ) -> Result<T, Failure> {
        let status = response.status();
        if status == StatusCode::UNAUTHORIZED {
            let ending = ending(&response);
            self.heard(token, ending);
            return Err(Failure::Stopped(ending_words(ending, doing)));
        }
        if status == StatusCode::UPGRADE_REQUIRED {
            self.update_required.store(true, Ordering::SeqCst);
            return Err(Failure::Stopped(refusal(response).await));
        }
        if matches!(
            status,
            StatusCode::BAD_REQUEST
                | StatusCode::FORBIDDEN
                | StatusCode::NOT_FOUND
                | StatusCode::CONFLICT
        ) {
            return Err(refused(doing, status, response).await);
        }
        if !status.is_success() {
            return Err(Failure::Problem(format!(
                "Couldn't {doing}. The server answered {status}."
            )));
        }
        let not_understood = || {
            Failure::Problem(format!(
                "Couldn't {doing}. The server's answer wasn't understood."
            ))
        };
        let body = match response.bytes().await {
            Ok(body) => body,
            // A write's answer lost on its way: whether it was applied isn't known.
            Err(_) if sent == Sent::Once => return Err(Failure::Unknown(unconfirmed(doing))),
            Err(_) => return Err(not_understood()),
        };
        serde_json::from_slice(&body).map_err(|_| not_understood())
    }
}

/// A POST of `body` as JSON, or of nothing, to `path` on `server`.
fn post<B: Serialize>(sync: &Sync, server: &str, path: &str, body: Option<&B>) -> RequestBuilder {
    let post = sync.http.post(format!("{server}{path}"));
    match body {
        Some(body) => post.json(body),
        None => post,
    }
}

/// What a write that was sent and not confirmed says, without the server's own words.
fn unconfirmed(doing: &str) -> String {
    format!(
        "Couldn't {doing}: the server didn't confirm it. Check whether it was saved before trying again."
    )
}

/// A 5xx's own words, when it gave a `Refusal`: the cloud app's "Not saved. The clinic's server can't be reached."
async fn server_words(response: Response) -> Option<String> {
    let body = response.bytes().await.ok()?;
    serde_json::from_slice::<Refusal>(&body)
        .ok()
        .map(|refusal| refusal.problem)
}

/// The words of a refusal that is neither a `Refusal` nor a ValidationProblem: a message, or a list of errors.
#[derive(serde::Deserialize)]
struct Said {
    message: Option<String>,
    #[serde(default)]
    errors: Vec<String>,
}

/// A refusal in the server's words: a `Refusal` (`{"problem": …}`), as sign-in reads one, or ASP.NET's ValidationProblem
/// (`{"errors": {"field": ["message"]}}`), its messages together in field order; with neither, the status. A `copy`
/// beside them is read on its own, so a body whose copy isn't understood still gives its words.
async fn refused(doing: &str, status: StatusCode, response: Response) -> Failure {
    #[derive(serde::Deserialize)]
    struct Named {
        copy: Option<CopyOf>,
    }
    let body = response.bytes().await.unwrap_or_default();
    let copy = serde_json::from_slice::<Named>(&body)
        .ok()
        .and_then(|named| named.copy);
    let (problem, fields) = if let Ok(refusal) = serde_json::from_slice::<Refusal>(&body) {
        (refusal.problem, BTreeMap::new())
    } else if let Ok(validation) = serde_json::from_slice::<ValidationProblem>(&body)
        && !validation.errors.is_empty()
    {
        let problem = validation
            .errors
            .values()
            .flatten()
            .map(String::as_str)
            .collect::<Vec<_>>()
            .join(" ");
        (problem, validation.errors)
    } else if let Ok(said) = serde_json::from_slice::<Said>(&body)
        && let Some(words) = said
            .message
            .or_else(|| (!said.errors.is_empty()).then(|| said.errors.join(" ")))
    {
        // The dictation API's refusals: `{"error", "message"}`, and its reviews' `{"errors": ["…"]}`.
        (words, BTreeMap::new())
    } else {
        (
            format!("Couldn't {doing}. The server answered {status}."),
            BTreeMap::new(),
        )
    };
    Failure::Refused {
        status: status.as_u16(),
        problem,
        fields,
        copy,
    }
}

#[cfg(test)]
mod tests {
    use std::sync::Mutex;

    use serde_json::{Value, json};

    use super::*;
    use crate::sync::tests::{
        client_with, credentials, memory_store, offline_session, saved, server_that_applies,
        session,
    };
    use crate::sync::{Ending, REVOKED};
    use crate::test_support::{FakeServer, HANG_UP, REVOKED_STATUS, SIGN_IN_ENDED, nothing_there};

    /// Answers every request with `json`, 200.
    fn answering(json: Value) -> FakeServer {
        FakeServer::start(move |_| (200, json.to_string()))
    }

    fn signed_in(servers: &[&str]) -> Sync {
        client_with(servers, &credentials(Some(offline_session())))
    }

    /// Off-site the clinic's server can't answer: a request goes first to the server that last answered, a round's or
    /// another request's, and the clinic's is asked no more; until one has, the built-in order stands.
    #[tokio::test]
    async fn a_request_goes_first_to_the_server_that_last_answered() {
        let clinic = FakeServer::start(|_| (503, "{}".to_owned()));
        let cloud = FakeServer::start(|request| {
            if request.0.contains("/api/sync/") {
                server_that_applies(request)
            } else {
                (200, json!("cloud").to_string())
            }
        });
        let client = signed_in(&[&clinic.url, &cloud.url]);

        let first: Answered<String> = client.get("check", "/api/check").await.unwrap();
        assert_eq!(first.value, "cloud");
        assert_eq!(first.server, cloud.url);
        assert_eq!(
            clinic.requests().len(),
            1,
            "asked first, with no answer yet"
        );
        let second: Answered<String> = client.get("check", "/api/check").await.unwrap();
        assert_eq!(second.server, cloud.url);
        assert_eq!(clinic.requests().len(), 1, "not asked again");

        let after_round = signed_in(&[&clinic.url, &cloud.url]);
        let report = after_round.round(&memory_store()).await;
        assert_eq!(report.server.as_deref(), Some(cloud.url.as_str()));
        let asked = clinic.requests().len();
        let answered: Answered<String> = after_round.get("check", "/api/check").await.unwrap();
        assert_eq!(answered.server, cloud.url);
        assert_eq!(clinic.requests().len(), asked, "the round's answer counts");
    }

    /// A read that a server can't be reached for, hangs up on, or answers 5xx to is passed over for the next, a GET or a
    /// repeatable POST; the request carries the session's token, and the body as JSON or none.
    #[tokio::test]
    async fn a_read_passes_over_a_server_that_cant_answer() {
        let hangs_up = FakeServer::start(|_| (HANG_UP, String::new()));
        let cant = FakeServer::start(|_| (503, "{}".to_owned()));
        let answers = answering(json!({ "charts": [] }));
        let client = signed_in(&[&nothing_there(), &hangs_up.url, &cant.url, &answers.url]);

        let answered: Answered<Value> = client
            .post_repeatable("read", "/api/read", Some(&json!({ "since": "0" })))
            .await
            .unwrap();

        assert_eq!(answered.value, json!({ "charts": [] }));
        assert_eq!(answered.server, answers.url);
        assert_eq!(answered.token, "the-token");
        assert_eq!(hangs_up.requests().len(), 1);
        assert_eq!(cant.requests().len(), 1);
        assert_eq!(
            answers.requests(),
            [(
                "POST /api/read".to_owned(),
                Some("Bearer the-token".to_owned()),
                json!({ "since": "0" }).to_string()
            )]
        );
        let again = signed_in(&[&cant.url, &answers.url]);
        let _: Answered<Value> = again
            .post_repeatable("read", "/api/read", NO_BODY)
            .await
            .unwrap();
        assert_eq!(answers.requests()[1].2, "", "no body");
        let _: Answered<Value> = signed_in(&[&hangs_up.url, &cant.url, &answers.url])
            .get("read", "/api/read")
            .await
            .unwrap();
        assert_eq!(answers.requests().len(), 3);
    }

    /// A write goes to the next server only when the one before couldn't be connected to, and then once. Once a server
    /// has been sent it, a 503 or a hang-up is its answer, the next server is never sent it, and the caller hears it
    /// wasn't confirmed, in the server's own words when its 5xx gave any.
    #[tokio::test]
    async fn a_write_is_never_sent_twice() {
        let next = answering(json!({ "saved": true }));
        let write = |servers: &[&str]| {
            let client = signed_in(servers);
            async move {
                client
                    .post::<_, Value>(
                        "save the review",
                        "/api/save",
                        Some(&json!({ "note": "Synthetic" })),
                    )
                    .await
            }
        };
        let unconfirmed = Failure::Unknown(
            "Couldn't save the review: the server didn't confirm it. Check whether it was saved before trying again."
                .to_owned(),
        );

        let cant = FakeServer::start(|_| (503, "{}".to_owned()));
        assert_eq!(
            write(&[&cant.url, &next.url]).await.unwrap_err(),
            unconfirmed
        );
        assert_eq!(cant.requests().len(), 1);
        assert!(
            next.requests().is_empty(),
            "not sent to the next after a 503"
        );

        let not_saved = FakeServer::start(|_| {
            (
                503,
                json!({ "problem": "Not saved. The clinic's server can't be reached." })
                    .to_string(),
            )
        });
        assert_eq!(
            write(&[&not_saved.url, &next.url]).await.unwrap_err(),
            Failure::Unknown("Not saved. The clinic's server can't be reached.".to_owned())
        );
        assert!(next.requests().is_empty());

        let hangs_up = FakeServer::start(|_| (HANG_UP, String::new()));
        assert_eq!(
            write(&[&hangs_up.url, &next.url]).await.unwrap_err(),
            unconfirmed
        );
        assert_eq!(hangs_up.requests().len(), 1, "received");
        assert!(
            next.requests().is_empty(),
            "not sent to the next after a hang-up"
        );

        let answered = write(&[&nothing_there(), &next.url]).await.unwrap();
        assert_eq!(answered.value, json!({ "saved": true }));
        assert_eq!(answered.server, next.url);
        assert_eq!(
            next.requests().len(),
            1,
            "sent once, past a refused connection"
        );

        let address = nothing_there();
        let Err(Failure::Unreachable(words)) = write(&[&address]).await else {
            panic!("reached");
        };
        assert!(
            words.starts_with(&format!("Couldn't connect to {address} (")),
            "{words}"
        );
    }

    /// With no server reached, the words list each and why; with every one that answered answering 5xx, they say what
    /// the first answered.
    #[tokio::test]
    async fn with_no_server_that_can_answer_the_request_is_unreachable() {
        let address = nothing_there();
        let Err(Failure::Unreachable(words)) = signed_in(&[&address])
            .get::<Value>("check", "/api/check")
            .await
        else {
            panic!("reached");
        };
        assert!(
            words.starts_with(&format!("Couldn't connect to {address} (")),
            "{words}"
        );

        let cant = FakeServer::start(|_| (503, "{}".to_owned()));
        assert_eq!(
            signed_in(&[&nothing_there(), &cant.url])
                .get::<Value>("check", "/api/check")
                .await
                .unwrap_err(),
            Failure::Unreachable(
                "Couldn't check. The server answered 503 Service Unavailable.".to_owned()
            )
        );
    }

    /// A refusal is read in the server's words, a Refusal's or a ValidationProblem's by field, and stands: the next
    /// server isn't asked. One without either says the status; any other status is a problem.
    #[tokio::test]
    async fn a_refusal_is_read_in_the_servers_words() {
        let refuses = FakeServer::start(|request| {
            if request.0.contains("forbidden") {
                (
                    403,
                    json!({ "problem": "That account is not one you can change here." })
                        .to_string(),
                )
            } else if request.0.contains("invalid") {
                (
                    400,
                    json!({
                        "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                        "title": "One or more validation errors occurred.",
                        "status": 400,
                        "errors": { "note": ["Write a note."], "outcome": ["Choose an outcome."] }
                    })
                    .to_string(),
                )
            } else if request.0.contains("conflict") {
                (409, "{}".to_owned())
            } else {
                (429, "{}".to_owned())
            }
        });
        let next = answering(json!(null));
        let client = signed_in(&[&refuses.url, &next.url]);
        let post = |path: &'static str| client.post::<_, Value>("save", path, Some(&()));

        assert_eq!(
            post("/forbidden").await.unwrap_err(),
            Failure::Refused {
                status: 403,
                problem: "That account is not one you can change here.".to_owned(),
                fields: BTreeMap::new(),
                copy: None
            }
        );
        assert_eq!(
            post("/invalid").await.unwrap_err(),
            Failure::Refused {
                status: 400,
                problem: "Write a note. Choose an outcome.".to_owned(),
                fields: BTreeMap::from([
                    ("note".to_owned(), vec!["Write a note.".to_owned()]),
                    ("outcome".to_owned(), vec!["Choose an outcome.".to_owned()]),
                ]),
                copy: None
            }
        );
        assert_eq!(
            String::from(post("/conflict").await.unwrap_err()),
            "Couldn't save. The server answered 409 Conflict."
        );
        assert_eq!(
            post("/busy").await.unwrap_err(),
            Failure::Problem(
                "Couldn't save. The server answered 429 Too Many Requests.".to_owned()
            )
        );
        assert!(next.requests().is_empty(), "a refusal stands");
    }

    /// The sign-in's end and a too-old build end where they end for the sync requests (sync.rs's
    /// only_the_revoked_marker_leads_to_the_wipe): the remote wipe's marker told to main.rs, the session kept until the
    /// wipe; the 12-hour marker told, the session kept; a plain 401 told, the session ended and its token kept; a 426
    /// asking for the update, nothing ended. Nothing more is sent.
    #[tokio::test]
    async fn the_sign_ins_end_and_a_too_old_build_stop_a_request_as_they_stop_a_round() {
        let mut ended = offline_session();
        ended["ended"] = json!(true);
        for (status, ending, kept, words) in [
            (
                REVOKED_STATUS,
                Some(Ending::Revoked),
                offline_session(),
                REVOKED.to_owned(),
            ),
            (
                SIGN_IN_ENDED,
                Some(Ending::SignIn),
                offline_session(),
                "Sign-in expired. Sign in again to check.".to_owned(),
            ),
            (
                401,
                Some(Ending::Session),
                ended,
                "The session ended. Sign in again to check.".to_owned(),
            ),
            (
                426,
                None,
                offline_session(),
                "Update needed. The server syncs only with a newer SwiftChart.".to_owned(),
            ),
        ] {
            let server = FakeServer::start(move |_| (status, "{}".to_owned()));
            let next = answering(json!(null));
            let credentials = credentials(Some(offline_session()));
            let client = client_with(&[&server.url, &next.url], &credentials);

            let failure = client
                .get::<Value>("check", "/api/check")
                .await
                .unwrap_err();

            assert_eq!(failure, Failure::Stopped(words), "{status}");
            assert_eq!(client.take_ending(), ending, "{status}");
            assert_eq!(client.take_update_required(), status == 426, "{status}");
            assert_eq!(saved(&credentials), Some(kept), "{status}");
            assert_eq!(client.session_ended(), status == 401, "{status}");
            assert!(next.requests().is_empty(), "{status}: nothing more is sent");
        }
    }

    /// The token returned is the one the request was made with, even when the person signs out while it's on its way:
    /// the caller's check before it stores anything then refuses it.
    #[tokio::test]
    async fn the_token_returned_is_the_one_the_request_was_made_with() {
        let (heard, mut hearing) = tokio::sync::mpsc::unbounded_channel();
        let (go, going) = std::sync::mpsc::channel::<()>();
        let going = Mutex::new(going);
        let server = FakeServer::start(move |_| {
            heard.send(()).unwrap();
            going.lock().unwrap().recv().unwrap();
            (200, "[]".to_owned())
        });
        let credentials = credentials(Some(offline_session()));
        let client = client_with(&[&server.url], &credentials);

        let (answered, ()) = tokio::join!(client.get::<Vec<Value>>("check", "/api/check"), async {
            hearing.recv().await.unwrap();
            client.forget_kept().unwrap();
            go.send(()).unwrap();
        });

        let answered = answered.unwrap();
        assert_eq!(answered.token, "the-token");
        assert_eq!(saved(&credentials), None, "signed out");
        assert!(
            client
                .with_clinician(Some(&answered.token), |_| Ok(()))
                .is_err()
        );
    }

    /// Signed out, a request fails without touching the network.
    #[tokio::test]
    async fn signed_out_a_request_sends_nothing() {
        let server = answering(session());
        let client = client_with(&[&server.url], &credentials(None));

        assert_eq!(
            client
                .get::<Value>("check", "/api/check")
                .await
                .unwrap_err(),
            Failure::Stopped("Sign in to check.".to_owned())
        );
        assert_eq!(
            client
                .post::<_, Value>("save", "/api/save", NO_BODY)
                .await
                .unwrap_err(),
            Failure::Stopped("Sign in to save.".to_owned())
        );
        assert!(server.requests().is_empty());
    }

    /// A session the server ended keeps its token only for the round's probe: a request, a read or a write, sends
    /// nothing with it, even from a caller that forgot to check, and stops in the words a 401 that ended it gives.
    #[tokio::test]
    async fn an_ended_sessions_token_is_never_sent() {
        let server = answering(json!([]));
        let mut ended = offline_session();
        ended["ended"] = json!(true);
        let client = client_with(&[&server.url], &credentials(Some(ended)));

        assert_eq!(
            client
                .get::<Value>("check", "/api/check")
                .await
                .unwrap_err(),
            Failure::Stopped("The session ended. Sign in again to check.".to_owned())
        );
        assert_eq!(
            client
                .post_repeatable::<_, Value>("read", "/api/read", NO_BODY)
                .await
                .unwrap_err(),
            Failure::Stopped("The session ended. Sign in again to read.".to_owned())
        );
        assert_eq!(
            client
                .post::<_, Value>("save", "/api/save", NO_BODY)
                .await
                .unwrap_err(),
            Failure::Stopped("The session ended. Sign in again to save.".to_owned())
        );
        assert!(server.requests().is_empty(), "nothing sent");
        assert_eq!(client.take_ending(), None, "nothing new to tell the lock");
    }

    /// A refusal that names the copy that refused, beside its words, gives the copy too; one whose copy isn't
    /// understood still gives its words.
    #[tokio::test]
    async fn a_refusal_gives_the_copy_it_names() {
        let refuses = FakeServer::start(|request| {
            let copy = if request.0.contains("named") {
                json!({ "site": "cloud", "watermark": "100", "position": "16/B374D848" })
            } else {
                json!("not a copy")
            };
            (
                403,
                json!({ "problem": "Not one of your patients.", "code": "not-on-panel", "copy": copy })
                    .to_string(),
            )
        });
        let client = signed_in(&[&refuses.url]);

        let Err(Failure::Refused { problem, copy, .. }) =
            client.get::<Value>("open this chart", "/named").await
        else {
            panic!("not refused");
        };
        assert_eq!(problem, "Not one of your patients.");
        assert_eq!(
            copy,
            Some(CopyOf {
                site: "cloud".to_owned(),
                watermark: "100".to_owned(),
                position: Some("16/B374D848".to_owned())
            })
        );
        let Err(Failure::Refused { problem, copy, .. }) =
            client.get::<Value>("open this chart", "/garbled").await
        else {
            panic!("not refused");
        };
        assert_eq!(
            (problem.as_str(), copy),
            ("Not one of your patients.", None)
        );
    }
}
