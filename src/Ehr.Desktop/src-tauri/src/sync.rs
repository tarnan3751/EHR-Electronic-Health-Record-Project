//! The sync client. Every network call the app makes is here, in Rust; the web view makes none (AGENTS.md).
//!
//! A round tries the servers in order, on-site first, until one completes it. It pulls what changed since the
//! watermark, then sends the outbox in batches. Both are safe to repeat, on either server: a pull only moves a phrase
//! forward (store.rs), and each change carries its key, so one that reached the server before its answer was lost
//! comes back as a duplicate.
//!
//! Signing in and out are here too. The session a sign-in returns is kept in the credential store (key.rs), so it
//! outlasts the app. Every sync request carries its token: signed out, a round sends nothing, and a server that
//! refuses the token (401) ends the session here too, unless it says the sign-in's 12 hours are over ("Ehr-Sign-In:
//! ended", the expansion plan's step 19a): then the session and its offline copy are kept, and nothing more is sent
//! until a full sign-in. An ended session opens nothing, but its token is kept, not forgotten, until the person signs
//! out here or signs in again (step 20's final review): a round then only presents it, every 5 minutes (main.rs), and
//! applies nothing, so that an administrator who revokes it afterwards, after disabling the account, say, still
//! reaches this computer. Either way main.rs hears of it (take_ending) and locks the window. A 401 that says an
//! administrator revoked the sign-in ("Ehr-Sign-In: revoked", step 20) keeps the session too, and main.rs deletes
//! everything the app keeps here, the session last (wipe.rs): nothing else ever leads there. Every request says the
//! app's version (Ehr-Desktop-Version); a server that refuses it as too old (426, step 20's minimum version) is a
//! problem like any other here, said in its words, and main.rs checks for the update at once. So is the lock's check of
//! the password at the server (unlock), and the lock's full sign-in (sign_in_answer), which say when no server could
//! answer, so the lock can check the password on this computer instead.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Mutex, MutexGuard, PoisonError};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use ehr_desktop::{charts::Chart, draft_sync};

use keyring_core::Entry;
use reqwest::{Client, RequestBuilder, Response, StatusCode, Url};
use serde::de::DeserializeOwned;
use uuid::Uuid;

use crate::api::{PullResponse, PushRequest, PushResponse, Refusal, Session, SignIn};
use crate::key;
use crate::store::{self, Store};

pub mod request;

/// The servers this build was made for, in the order they're tried, separated by commas: EHR_BUILD_SERVERS as it was
/// when the app was compiled, or without it the local server stack's, the on-prem app on the clinic network, then the
/// cloud app over the internet. A release build uses these and nothing else, so it can't be started pointing at someone
/// else's server (the expansion plan's step 20); a development build takes EHR_SYNC_SERVERS in their place. HTTPS only
/// in a release build. A sign-in is tied to the servers it was made with (main.rs): started with others, the app
/// forgets it before anything is sent.
const BUILT_IN_SERVERS: &str = match option_env!("EHR_BUILD_SERVERS") {
    Some(servers) => servers,
    None => "https://ehr.example.com:8443,https://ehr-remote.example.com:9443",
};
const PATH: &str = "/api/sync/quick-texts";
const SIGN_IN: &str = "/api/desktop/sign-in";
const SIGN_OUT: &str = "/api/desktop/sign-out";
const UNLOCK: &str = "/api/desktop/unlock";
/// On a 401, says the token was refused only because the sign-in's 12 hours are over ("ended"), or because an
/// administrator revoked it ("revoked") (DesktopTokenHandler.cs).
const SIGN_IN_HEADER: &str = "ehr-sign-in";
/// The app's version, on every request, for the server's minimum (src/Ehr.Web/Api/Desktop/DesktopUpdates.cs).
const VERSION_HEADER: &str = "ehr-desktop-version";
/// How long the lock waits for a server to check the password before it checks it here.
const UNLOCK_WAIT: Duration = Duration::from_secs(5);
const OFFLINE_PANEL: &str = "/api/desktop/offline-panel";
/// The most the server takes in one push (QuickTextSync.MaxOperations).
const BATCH: usize = 100;
/// What an ended session's round asks for: changes since a watermark no transaction reaches, so nothing comes back.
const PROBE: &str = "/api/sync/quick-texts?since=18446744073709551615";
/// Said of an ended session: the window's lock asks for a full sign-in (main.rs).
const ENDED: &str = "Signed out. Sign in again.";
/// Said of the offline charts to an account that isn't a clinician's; the page doesn't offer them (frontend/js/views.js).
const NOT_A_CLINICIAN: &str = crate::asking::NOT_CLINICIAN;

pub struct Sync {
    http: Client,
    servers: Vec<String>,
    /// Where the session is kept between launches: the credential store's entry (key.rs), or in tests a mock store's.
    saved: Entry,
    /// The session, as saved; none while signed out.
    session: Mutex<Option<Session>>,
    /// How the server last ended the sign-in or the session, until main.rs takes it.
    ending: Mutex<Option<Ending>>,
    /// A server refused this version as too old (426), until main.rs takes it.
    update_required: AtomicBool,
    /// The server that last answered a round or a request a person asked for, which such a request tries first
    /// (request.rs); none until one has.
    last_answered: Mutex<Option<String>>,
    /// The cloud app's protected note of this session's latest save (Ehr-Last-Save, request.rs), with the token it was
    /// answered for: sent back on that token's requests so the cloud app answers them from where the save can be seen.
    /// In memory only, never in the credential store or a log.
    last_save: Mutex<Option<(String, String)>>,
    /// A chart open under emergency access, held in memory for this session's one open (patients.rs), and the open an
    /// answer may still be held for: never in the store or the credential store.
    emergency: Mutex<crate::patients::Emergency>,
}

/// How the server ended things, for the lock (main.rs).
#[derive(Debug, PartialEq, Clone, Copy)]
pub enum Ending {
    /// The sign-in's 12 hours are over: the session is kept, and a full sign-in is needed.
    SignIn,
    /// The session is over: ended here, opening nothing, its token kept for a later revocation to reach.
    Session,
    /// An administrator revoked the sign-in: everything the app keeps here is to be deleted (main.rs). The session is
    /// kept until then, so a start after a crash halfway is told again.
    Revoked,
}

/// What the server said of the lock's password.
#[derive(Debug, PartialEq)]
pub enum Unlock {
    Unlocked,
    /// A wrong password, or the account is now locked out: in words for the person. Never checked here after this.
    Refused(String),
    /// The sign-in's 12 hours are over.
    SignInEnded,
    /// The session is over.
    SessionOver,
    /// An administrator revoked the sign-in.
    Revoked,
    /// No server could check it.
    Unreachable,
}

/// Why a sign-in didn't happen.
#[derive(Debug, PartialEq)]
pub enum SignInFailure {
    /// A server answered no.
    Refused(String),
    /// None answered, or the one that did couldn't complete it (a 5xx: the cloud app answers 503 while the clinic's
    /// server can't be reached).
    Unreachable(String),
}

impl From<SignInFailure> for String {
    fn from(failure: SignInFailure) -> String {
        match failure {
            SignInFailure::Refused(problem) | SignInFailure::Unreachable(problem) => problem,
        }
    }
}

/// How a round went. `server` answered, if any did; `problem` says why the round didn't finish. Changes not sent
/// stay in the outbox for the next round.
#[derive(Debug, PartialEq)]
pub struct Report {
    pub server: Option<String>,
    pub problem: Option<String>,
}

enum Failure {
    /// No answer came back: nothing listening, no such host, a certificate this computer doesn't trust, a dropped
    /// connection, or no answer in time.
    Unreachable(String),
    /// The server refused the token (401), saying how (`ending`): the sign-in's 12 hours are over, an administrator
    /// revoked it, or otherwise the session is over (it expired or was revoked, or the account is locked out).
    TokenRefused(Ending),
    /// The server answered, but not with what the round needed.
    Problem(String),
    /// The server refused this version as too old (426), saying so.
    UpdateRequired(String),
}

impl From<store::Error> for Failure {
    fn from(error: store::Error) -> Self {
        Failure::Problem(error.to_string())
    }
}

impl Sync {
    /// `version` is the app's, which every request says.
    pub fn from_environment(saved: Entry, version: &str) -> Result<Sync, String> {
        let release = !cfg!(debug_assertions);
        let servers = servers_for(std::env::var("EHR_SYNC_SERVERS").ok(), release);
        Sync::new(parse_servers(&servers, release)?, saved, version)
    }

    /// The servers, in the order they're tried.
    pub fn servers(&self) -> &[String] {
        &self.servers
    }

    /// HTTPS is checked against the OS's trusted certificates, as a browser would. `saved` is where the session is
    /// kept; the one in it, if any, carries on. `version` goes with every request.
    pub fn new(servers: Vec<String>, saved: Entry, version: &str) -> Result<Sync, String> {
        let mut headers = reqwest::header::HeaderMap::new();
        headers.insert(
            VERSION_HEADER,
            reqwest::header::HeaderValue::from_str(version)
                .map_err(|_| format!("{version} isn't a version"))?,
        );
        // Only the servers named answer: a redirect to another host is an answer from that host, which could carry the
        // remote wipe's marker (step 20's final review), so none is followed.
        let http = Client::builder()
            .redirect(reqwest::redirect::Policy::none())
            .default_headers(headers)
            .connect_timeout(Duration::from_secs(3))
            .timeout(Duration::from_secs(20))
            .build()
            .map_err(|error| format!("sync client: {}", reason(&error)))?;
        let servers = servers
            .into_iter()
            .map(|server| server.trim_end_matches('/').to_owned())
            .collect();
        let session = Mutex::new(key::read_session(&saved));
        Ok(Sync {
            http,
            servers,
            saved,
            session,
            ending: Mutex::new(None),
            update_required: AtomicBool::new(false),
            last_answered: Mutex::new(None),
            last_save: Mutex::new(None),
            emergency: Mutex::new(crate::patients::Emergency::default()),
        })
    }

    /// The account the kept session is for, a clinician's or an administrator's, however old it is; none while signed
    /// out.
    pub fn account_id(&self) -> Option<Uuid> {
        self.session()
            .as_ref()
            .and_then(|session| session.offline_access.as_ref())
            .map(|access| access.clinician_id)
    }

    /// Until when the kept session lets the offline copy be opened without a sign-in, by this computer's clock; none
    /// while signed out, or for a session from a server too old to say.
    pub fn offline_until(&self) -> Option<SystemTime> {
        self.session()
            .as_ref()?
            .offline_access
            .as_ref()
            .map(|access| UNIX_EPOCH + Duration::from_secs(access.expires_unix_seconds))
    }

    /// How the server last ended the sign-in or the session, once.
    pub fn take_ending(&self) -> Option<Ending> {
        self.ending
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .take()
    }

    /// Whether a server refused this version as too old since this was last asked.
    pub fn take_update_required(&self) -> bool {
        self.update_required.swap(false, Ordering::SeqCst)
    }

    fn ended(&self, ending: Ending) {
        *self.ending.lock().unwrap_or_else(PoisonError::into_inner) = Some(ending);
    }

    /// Forgets the kept session here only: the server ends it at its 12 hours.
    pub fn forget_kept(&self) -> Result<(), String> {
        match self.token() {
            Some(token) => self.forget(&token),
            None => Ok(()),
        }
    }

    /// The server ended the kept session: it opens nothing, and a round only presents its token.
    pub fn session_ended(&self) -> bool {
        self.session().as_ref().is_some_and(|session| session.ended)
    }

    /// The name of the person signed in, for the page; none while signed out.
    pub fn account(&self) -> Option<String> {
        self.session()
            .as_ref()
            .map(|session| session.display_name.clone())
    }

    /// The clinic's time zone the sign-in named, for the window's own times; none while signed out, or from a sign-in
    /// to an older server.
    pub fn clinic_time_zone(&self) -> Option<String> {
        self.session()
            .as_ref()
            .and_then(|session| session.clinic_time_zone.clone())
    }

    /// Whether the kept session is a clinician's, who has offline charts; false while signed out.
    pub fn is_clinician(&self) -> bool {
        self.session().as_ref().is_some_and(Session::is_clinician)
    }

    /// Whether the kept session is an administrator's, who has the administration screens; false while signed out.
    pub fn is_admin(&self) -> bool {
        self.session().as_ref().is_some_and(Session::is_admin)
    }

    /// Whether the session kept now is still the one `token` is from, and not ended: an answer to a request made with
    /// it belongs to the person signed in now.
    /// The chart held under emergency access, and the open wanted (patients.rs).
    pub(crate) fn emergency(&self) -> MutexGuard<'_, crate::patients::Emergency> {
        self.emergency
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
    }

    pub fn still_signed_in_with(&self, token: &str) -> bool {
        self.session()
            .as_ref()
            .is_some_and(|session| session.token == token && !session.ended)
    }

    pub fn offline_available(&self) -> bool {
        self.with_clinician(None, |_| Ok(())).is_ok()
    }

    /// with_account, for a clinician's session only: the offline charts, drafts and recordings, which the server keeps
    /// to clinicians (EhrPolicies.DesktopClinician). Nothing is asked of the server for any other session.
    pub fn with_clinician<T>(
        &self,
        token: Option<&str>,
        action: impl FnOnce(Uuid) -> Result<T, String>,
    ) -> Result<T, String> {
        self.with_session(token, true, action)
    }

    /// Hold the session lock during a local read or write so a concurrent sign-out cannot change which account owns
    /// it, a clinician's or an administrator's, while its 30 days last: the lock's record. Callers acquire the store
    /// lock first.
    pub fn with_account<T>(
        &self,
        token: Option<&str>,
        action: impl FnOnce(Uuid) -> Result<T, String>,
    ) -> Result<T, String> {
        self.with_session(token, false, action)
    }

    fn with_session<T>(
        &self,
        token: Option<&str>,
        clinician: bool,
        action: impl FnOnce(Uuid) -> Result<T, String>,
    ) -> Result<T, String> {
        let session = self.session();
        let current = session
            .as_ref()
            .filter(|current| token.is_none_or(|token| token == current.token.as_str()))
            .ok_or_else(|| "Sign in as a clinician to use offline charts.".to_owned())?;
        if clinician && !current.is_clinician() {
            return Err(NOT_A_CLINICIAN.to_owned());
        }
        if current.ended {
            return Err(ENDED.to_owned());
        }
        let access = current
            .offline_access
            .as_ref()
            .ok_or_else(|| "Offline charts unavailable. Sign out and sign in again.".to_owned())?;
        let now = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_err(|_| "Check this computer's clock before using offline charts.".to_owned())?;
        if now.as_secs() >= access.expires_unix_seconds {
            return Err("Offline access expired. Sign in again.".to_owned());
        }
        action(access.clinician_id)
    }

    /// The offline charts, with the token they were asked with and the copy the answer's headers named: a POST that
    /// only reads, so a repeatable one (request.rs).
    pub async fn download_panel(&self) -> Result<request::Answered<Vec<Chart>>, String> {
        let token = self
            .token()
            .ok_or_else(|| "Sign in to download charts.".to_owned())?;
        self.with_clinician(Some(&token), |_| Ok(()))?;
        Ok(self
            .post_repeatable("download charts", OFFLINE_PANEL, request::NO_BODY)
            .await?)
    }

    /// Signs in with the first server that answers, and keeps the session. That server's answer stands: trying the
    /// next with the same code would count as a second attempt. Err says why not, for the page to show the person.
    pub async fn sign_in(&self, email: &str, password: &str, code: &str) -> Result<(), String> {
        self.sign_in_answer(email, password, code)
            .await
            .map_err(String::from)
    }

    /// sign_in, saying whether a server refused it or none could complete it.
    pub async fn sign_in_answer(
        &self,
        email: &str,
        password: &str,
        code: &str,
    ) -> Result<(), SignInFailure> {
        let device = format!("{} desktop", std::env::consts::OS);
        let sign_in = SignIn {
            email,
            password,
            code,
            device: &device,
        };
        let response = self
            .first_answer("sign in", |server| {
                self.http.post(format!("{server}{SIGN_IN}")).json(&sign_in)
            })
            .await
            .map_err(SignInFailure::Unreachable)?;

        let status = response.status();
        if !status.is_success() {
            let problem = match response.json::<Refusal>().await {
                Ok(refusal) => refusal.problem,
                Err(_) => {
                    detail("sign in", &format!("the server answered {status}"));
                    TRY_AGAIN.to_owned()
                }
            };
            return Err(if status.is_server_error() {
                SignInFailure::Unreachable(problem)
            } else {
                SignInFailure::Refused(problem)
            });
        }
        let session: Session = response.json().await.map_err(|error| {
            detail(
                "sign in",
                &format!("the answer wasn't understood ({})", reason(&error)),
            );
            SignInFailure::Refused(TRY_AGAIN.to_owned())
        })?;

        let mut current = self.session();
        key::save_session(&self.saved, &session).map_err(SignInFailure::Refused)?;
        *current = Some(session);
        self.forget_last_save();
        Ok(())
    }

    /// The lock's password, checked by the first server that answers, for the session's own account
    /// (/api/desktop/unlock): its answer stands, so a wrong password is never checked again here. A server that can't
    /// check it (a 5xx) is passed over, and with none that can, Unreachable says to check it on this computer.
    pub async fn unlock(&self, password: &str) -> Unlock {
        let Some(token) = self.token() else {
            return Unlock::SessionOver;
        };
        for server in &self.servers {
            let sent = self
                .http
                .post(format!("{server}{UNLOCK}"))
                .bearer_auth(&token)
                .timeout(UNLOCK_WAIT)
                .json(&serde_json::json!({ "password": password }))
                .send()
                .await;
            let Ok(response) = sent else { continue };
            let status = response.status();
            if status.is_success() {
                return Unlock::Unlocked;
            }
            if status == StatusCode::UNAUTHORIZED {
                let ending = ending(&response);
                self.heard(&token, ending);
                return match ending {
                    Ending::Revoked => Unlock::Revoked,
                    Ending::SignIn => Unlock::SignInEnded,
                    Ending::Session => Unlock::SessionOver,
                };
            }
            if status.is_server_error() {
                continue;
            }
            return Unlock::Refused(match response.json::<Refusal>().await {
                Ok(refusal) => refusal.problem,
                Err(_) => {
                    detail("unlock", &format!("the server answered {status}"));
                    TRY_AGAIN.to_owned()
                }
            });
        }
        Unlock::Unreachable
    }

    /// Ends the session on the first server that answers, if any does, then forgets it here whatever the answer: a
    /// server that can't be reached, or has already ended the session, doesn't keep the person signed in. One that says
    /// an administrator revoked it is told to main.rs instead, which deletes everything here, the session last.
    pub async fn sign_out(&self) -> Result<(), String> {
        let Some(token) = self.token() else {
            return Ok(());
        };
        let answered = self
            .first_answer("sign out", |server| {
                self.http
                    .post(format!("{server}{SIGN_OUT}"))
                    .bearer_auth(&token)
            })
            .await;
        if answered.is_ok_and(|response| revoked(&response)) {
            self.ended(Ending::Revoked);
            return Ok(());
        }
        self.forget(&token)
    }

    pub async fn round(&self, store: &Mutex<Store>) -> Report {
        let report = self.round_once(store).await;
        if let Some(server) = &report.server {
            self.answered_by(server);
        }
        report
    }

    async fn round_once(&self, store: &Mutex<Store>) -> Report {
        let Some(token) = self.token() else {
            return Report {
                server: None,
                problem: Some("Signed out.".to_owned()),
            };
        };
        if self.session_ended() {
            return self.probe(&token).await;
        }
        let mut unreachable = Vec::new();
        let mut answered = None;
        for server in &self.servers {
            match self.sync_with(server, &token, store).await {
                Ok(()) => {
                    return Report {
                        server: Some(server.clone()),
                        problem: None,
                    };
                }
                Err(Failure::Unreachable(reason)) => {
                    unreachable.push(format!("{server} ({reason})"))
                }
                Err(Failure::TokenRefused(ending)) => {
                    self.heard(&token, ending);
                    return Report {
                        server: Some(server.clone()),
                        problem: Some(ending_words(ending, "sync")),
                    };
                }
                Err(Failure::Problem(problem)) => {
                    answered.get_or_insert((server, problem));
                }
                Err(Failure::UpdateRequired(problem)) => {
                    self.update_required.store(true, Ordering::SeqCst);
                    answered.get_or_insert((server, problem));
                }
            }
        }

        match answered {
            Some((server, problem)) => Report {
                server: Some(server.clone()),
                problem: Some(problem),
            },
            None => Report {
                server: None,
                problem: Some(offline("sync", &unreachable)),
            },
        }
    }

    async fn sync_with(
        &self,
        server: &str,
        token: &str,
        store: &Mutex<Store>,
    ) -> Result<(), Failure> {
        let since = store::lock(store).watermark()?;
        let url = Url::parse_with_params(&format!("{server}{PATH}"), [("since", &since)]).map_err(
            |error| Failure::Problem(format!("{server} isn't a server address ({error}).")),
        )?;
        let pull: PullResponse = answer(
            "get changes",
            self.http.get(url).bearer_auth(token).send().await,
        )
        .await?;
        store::lock(store).apply_pull(&pull)?;

        loop {
            let batch = store::lock(store).pending(BATCH)?;
            if batch.is_empty() {
                break;
            }

            let push: PushResponse = answer(
                "send changes",
                self.http
                    .post(format!("{server}{PATH}"))
                    .bearer_auth(token)
                    .json(&PushRequest { operations: &batch })
                    .send()
                    .await,
            )
            .await?;

            let answered = batch
                .iter()
                .map(|operation| {
                    let result = push
                        .results
                        .iter()
                        .find(|result| result.key == operation.key);
                    result.map(|result| (operation, result))
                })
                .collect::<Option<Vec<_>>>()
                .ok_or_else(|| {
                    Failure::Problem("The server didn't answer for every change.".to_owned())
                })?;
            store::lock(store).apply_push(answered)?;
        }
        self.sync_clinical(server, token, store).await
    }

    async fn sync_clinical(
        &self,
        server: &str,
        token: &str,
        store: &Mutex<Store>,
    ) -> Result<(), Failure> {
        let Ok(owner) = self.with_clinician(Some(token), Ok) else {
            return Ok(());
        };
        let (since, patients) = store::lock(store).clinical_pull_scope(owner)?;
        if patients.is_empty() && store::lock(store).clinical_waiting(owner)? == 0 {
            return Ok(());
        }

        let pending = store::lock(store).clinical_pending(owner)?;
        for draft in pending {
            if self.with_clinician(Some(token), Ok).is_err() {
                return Ok(());
            }
            let result: draft_sync::PushResult = answer(
                "send a clinical draft",
                self.http
                    .post(format!("{server}/api/desktop/drafts/push"))
                    .bearer_auth(token)
                    .json(&draft)
                    .send()
                    .await,
            )
            .await?;
            let mut db = store::lock(store);
            self.with_clinician(Some(token), |_| {
                db.apply_clinical_answer(owner, &draft, result)
                    .map_err(Into::into)
            })
            .map_err(Failure::Problem)?;
        }

        #[derive(serde::Deserialize)]
        struct Pull {
            watermark: String,
            drafts: Vec<draft_sync::ServerDraft>,
        }
        let pull: Pull = answer(
            "get clinical draft changes",
            self.http
                .post(format!("{server}/api/desktop/drafts/pull"))
                .bearer_auth(token)
                .json(&serde_json::json!({"since": since, "patients": patients}))
                .send()
                .await,
        )
        .await?;
        {
            let mut db = store::lock(store);
            self.with_clinician(Some(token), |_| {
                db.apply_clinical_pull(owner, &since, &patients, &pull.watermark, &pull.drafts)
                    .map_err(Into::into)
            })
            .map_err(Failure::Problem)?;
        }
        self.sync_recording(server, token, owner, store).await
    }

    async fn sync_recording(
        &self,
        server: &str,
        token: &str,
        owner: Uuid,
        store: &Mutex<Store>,
    ) -> Result<(), Failure> {
        let Some(mut recording) = store::lock(store).next_recording(owner)? else {
            return Ok(());
        };
        let base = format!("{server}/api/desktop/offline-dictation");
        let patient = recording.patient.clone();
        let post = |route: &str, sequence: Option<usize>| -> Result<RequestBuilder, Failure> {
            let mut url =
                Url::parse_with_params(&format!("{base}/{route}"), [("patient", &patient)])
                    .map_err(|_| Failure::Problem("The server address is invalid.".to_owned()))?;
            if let Some(seq) = sequence {
                url.query_pairs_mut().append_pair("seq", &seq.to_string());
            }
            self.with_clinician(Some(token), |_| Ok(self.http.post(url).bearer_auth(token)))
                .map_err(Failure::Problem)
        };
        let save = |recording: &ehr_desktop::recordings::Recording| -> Result<(), Failure> {
            let db = store::lock(store);
            self.with_clinician(Some(token), |_| {
                db.checkpoint_recording(owner, recording)
                    .map_err(Into::into)
            })
            .map_err(Failure::Problem)
        };

        #[derive(serde::Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct Started {
            session_id: String,
            max_chunk_bytes: usize,
        }
        #[derive(serde::Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct Chunk {
            received_seq: usize,
        }
        #[derive(serde::Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct Refused {
            error: String,
            expected_seq: Option<usize>,
        }
        #[derive(serde::Deserialize)]
        struct Transcript {
            text: String,
            #[serde(rename = "final")]
            finished: bool,
        }
        #[derive(serde::Deserialize)]
        struct ResultBody {
            transcript: Transcript,
            sorting: String,
        }

        if recording.session.is_none() {
            let response = post("start", None)?.send().await;
            if response
                .as_ref()
                .is_ok_and(|r| r.status() == StatusCode::FORBIDDEN)
            {
                let db = store::lock(store);
                self.with_clinician(Some(token), |_| {
                    db.reject_recording(
                        owner,
                        &recording,
                        "Not transcribed. The patient is no longer one of your patients.",
                    )
                    .map_err(Into::into)
                })
                .map_err(Failure::Problem)?;
                return Ok(());
            }
            let session: Started = answer("start offline transcription", response).await?;
            if session.max_chunk_bytes == 0
                || !(16..=64).contains(&session.session_id.len())
                || !session
                    .session_id
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
            {
                detail(
                    "start offline transcription",
                    "the transcription session wasn't understood",
                );
                return Err(Failure::Problem(TRY_AGAIN.to_owned()));
            }
            recording.chunk_size = session.max_chunk_bytes.min(2 * 1024 * 1024);
            recording.session = Some(session.session_id);
            save(&recording)?;
        }

        let id = recording
            .session
            .clone()
            .expect("a transcription session was started");
        let total = recording.audio.len().div_ceil(recording.chunk_size);
        loop {
            let sequence = recording.next_seq;
            let uploading = sequence < total;
            let route = if uploading {
                "audio"
            } else if recording.stopped {
                "result"
            } else {
                "stop"
            };
            let request = post(&format!("{id}/{route}"), uploading.then_some(sequence))?;
            let response = if uploading {
                let start = sequence * recording.chunk_size;
                let end = (start + recording.chunk_size).min(recording.audio.len());
                request
                    .header(reqwest::header::CONTENT_TYPE, &recording.media_type)
                    .body(recording.audio[start..end].to_vec())
                    .send()
                    .await
            } else {
                request.send().await
            };
            let status = response.as_ref().ok().map(Response::status);
            if status == Some(StatusCode::NOT_FOUND) {
                // The sidecar may restart. Keep all audio and start a fresh session next round.
                recording.session = None;
                recording.next_seq = 0;
                recording.stopped = false;
                save(&recording)?;
                return Ok(());
            }
            if matches!(
                status,
                Some(
                    StatusCode::FORBIDDEN
                        | StatusCode::PAYLOAD_TOO_LARGE
                        | StatusCode::UNSUPPORTED_MEDIA_TYPE
                        | StatusCode::UNPROCESSABLE_ENTITY
                )
            ) {
                let db = store::lock(store);
                self.with_clinician(Some(token), |_| {
                    db.reject_recording(
                        owner,
                        &recording,
                        "Not transcribed. The server refused this recording.",
                    )
                    .map_err(Into::into)
                })
                .map_err(Failure::Problem)?;
                return Ok(());
            }

            if uploading {
                if let Ok(refusal) = response.as_ref()
                    && refusal.status() == StatusCode::CONFLICT
                {
                    let conflict = response
                        .expect("HTTP conflict")
                        .json::<Refused>()
                        .await
                        .map_err(|_| {
                            Failure::Problem("The server couldn't resume the recording.".to_owned())
                        })?;
                    if conflict.error == "out_of_order"
                        && let Some(next) = conflict.expected_seq
                        && next <= total
                        && next != sequence
                    {
                        recording.next_seq = next;
                        save(&recording)?;
                        return Ok(());
                    }
                    if conflict.error == "stopped" {
                        recording.next_seq = total;
                        recording.stopped = true;
                        save(&recording)?;
                        return Ok(());
                    }
                    return Err(Failure::Problem(
                        "The server couldn't resume the recording.".to_owned(),
                    ));
                }
                let chunk: Chunk = answer("send offline audio", response).await?;
                if chunk.received_seq != sequence {
                    return Err(Failure::Problem(
                        "The server didn't confirm part of the recording.".to_owned(),
                    ));
                }
                recording.next_seq += 1;
                save(&recording)?;
                continue;
            }

            let result: ResultBody = answer("transcribe offline audio", response).await?;
            recording.stopped = true;
            save(&recording)?;
            if result.sorting == "pending" {
                return Ok(());
            }
            let mut db = store::lock(store);
            let text = result.transcript.text.trim();
            self.with_clinician(Some(token), |_| {
                if !result.transcript.finished
                    || text.is_empty()
                    || text.len() > 65_536
                    || text.contains('\0')
                {
                    db.reject_recording(
                        owner,
                        &recording,
                        "Not transcribed. The transcript was incomplete.",
                    )
                } else {
                    db.finish_recording(owner, &recording, text)
                }
                .map_err(Into::into)
            })
            .map_err(Failure::Problem)?;
            return Ok(());
        }
    }

    /// An ended session's round: its token presented to each server in turn, as a round tries them, until one gives an
    /// answer other than a 5xx, for nothing but what it says of it. Only the remote wipe's marker changes anything
    /// (main.rs); nothing is sent, and nothing brought back is applied, whatever the answer. So with the clinic's server
    /// answering 503, the cloud app is asked too.
    async fn probe(&self, token: &str) -> Report {
        let mut unreachable = Vec::new();
        for server in &self.servers {
            let sent = self
                .http
                .get(format!("{server}{PROBE}"))
                .bearer_auth(token)
                .send()
                .await;
            match sent {
                Ok(response) if !response.status().is_server_error() => {
                    if response.status() == StatusCode::UNAUTHORIZED && revoked(&response) {
                        self.ended(Ending::Revoked);
                    }
                    return Report {
                        server: Some(server.clone()),
                        problem: Some(ENDED.to_owned()),
                    };
                }
                Ok(response) => unreachable.push(format!("{server} ({})", response.status())),
                Err(error) => unreachable.push(format!("{server} ({})", reason(&error))),
            }
        }
        Report {
            server: None,
            problem: Some(offline("sync", &unreachable)),
        }
    }

    /// Sends the request `to` makes for each server in turn, until one answers. Err says why none did.
    async fn first_answer(
        &self,
        doing: &str,
        to: impl Fn(&str) -> RequestBuilder,
    ) -> Result<Response, String> {
        let mut unreachable = Vec::new();
        for server in &self.servers {
            match to(server).send().await {
                Ok(response) => return Ok(response),
                Err(error) => unreachable.push(format!("{server} ({})", reason(&error))),
            }
        }
        Err(offline(doing, &unreachable))
    }

    fn session(&self) -> MutexGuard<'_, Option<Session>> {
        self.session.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn token(&self) -> Option<String> {
        self.session().as_ref().map(|session| session.token.clone())
    }

    /// The server refused `token`, not saying it was revoked: the session is marked ended, here and in the credential
    /// store, and told to main.rs, unless a sign-in has replaced it since `token` was sent. An entry the credential store
    /// couldn't write is ended in memory all the same, and refused again at the next launch.
    fn end(&self, token: &str) {
        let mut current = self.session();
        if let Some(session) = current.as_mut().filter(|session| session.token == token) {
            session.ended = true;
            let _ = key::save_session(&self.saved, session);
            self.ended(Ending::Session);
            self.forget_last_save();
        }
    }

    /// What a 401 that refused `token` leads to, the one way for every request that hears one: the remote wipe's marker
    /// is told to main.rs, the session kept until everything else here is deleted (main.rs, wipe.rs); the 12-hour
    /// marker keeps the session for a full sign-in; anything else ends it, its token kept for a revocation to reach
    /// (step 20's final review).
    ///
    /// The 12-hour marker, like a plain 401, says nothing of a sign-in that has replaced `token` since it was sent: a
    /// request still on its way when the same person signed in again would otherwise lock the fresh sign-in. The
    /// remote wipe's marker is told whatever token it refused: the account was revoked, and a sign-in made since, even
    /// a moment ago, must not keep this computer's copy from being deleted.
    fn heard(&self, token: &str, ending: Ending) {
        match ending {
            Ending::Revoked => self.ended(ending),
            Ending::SignIn => {
                let current = self
                    .session()
                    .as_ref()
                    .is_some_and(|session| session.token == token);
                if current {
                    self.ended(ending);
                }
            }
            Ending::Session => self.end(token),
        }
    }

    /// The session is gone or replaced: its last save's note goes with it (request.rs).
    fn forget_last_save(&self) {
        *self
            .last_save
            .lock()
            .unwrap_or_else(PoisonError::into_inner) = None;
    }

    /// `server` answered: the requests a person asks for try it first (request.rs).
    fn answered_by(&self, server: &str) {
        *self
            .last_answered
            .lock()
            .unwrap_or_else(PoisonError::into_inner) = Some(server.to_owned());
    }

    /// Forgets the session, here and in the credential store, unless a sign-in has replaced it since `token` was sent.
    fn forget(&self, token: &str) -> Result<(), String> {
        let mut current = self.session();
        if current
            .as_ref()
            .is_none_or(|session| session.token != token)
        {
            return Ok(());
        }
        *current = None;
        self.forget_last_save();
        key::delete(&self.saved)
    }
}

/// The built-in servers, or in a development build those `variable` names (EHR_SYNC_SERVERS), when it's set.
fn servers_for(variable: Option<String>, release: bool) -> String {
    match variable {
        Some(servers) if !release => servers,
        _ => BUILT_IN_SERVERS.to_owned(),
    }
}

/// The servers a comma-separated list names. `https_only`, in a release build: a plain-HTTP server, which anything on
/// this computer could stand in for, is refused, and the app can't sync until the list is put right.
fn parse_servers(list: &str, https_only: bool) -> Result<Vec<String>, String> {
    let servers: Vec<String> = list
        .split(',')
        .map(str::trim)
        .filter(|server| !server.is_empty())
        .map(str::to_owned)
        .collect();
    match servers
        .iter()
        .find(|server| https_only && !server.starts_with("https://"))
    {
        Some(server) => Err(format!("{server} isn't an HTTPS server.")),
        None => Ok(servers),
    }
}

/// What a request no server answered says: "Offline.". Each server that couldn't be reached, with why
/// ("https://ehr.example.com:8443 (Connection refused)"), goes to the detail line (`detail`) instead.
fn offline(doing: &str, unreachable: &[String]) -> String {
    detail(
        doing,
        &format!("no server answered: {}", unreachable.join(" or ")),
    );
    OFFLINE.to_owned()
}

/// Said of a request no server answered.
pub(crate) const OFFLINE: &str = "Offline.";
/// Said of an answer that went wrong in a way the person can do nothing about but ask again: a status no screen
/// expects, or a body that can't be read.
pub(crate) const TRY_AGAIN: &str = "Try again.";

/// The detail the words on screen leave out (which action, the status, the servers' addresses, the system's errors),
/// as one line on stderr, for whoever runs the app from a terminal or reads its output.
pub(crate) fn detail(doing: &str, detail: &str) {
    eprintln!("SwiftChart: {doing}: {detail}");
}

/// `doing` says what the request was for, in the problem if it fails: "get changes".
async fn answer<T: DeserializeOwned>(
    doing: &str,
    sent: reqwest::Result<Response>,
) -> Result<T, Failure> {
    let response = sent.map_err(|error| {
        if error.is_builder() {
            Failure::Problem(reason(&error))
        } else {
            Failure::Unreachable(reason(&error))
        }
    })?;

    let status = response.status();
    if status == StatusCode::UNAUTHORIZED {
        return Err(Failure::TokenRefused(ending(&response)));
    }
    if status == StatusCode::UPGRADE_REQUIRED {
        return Err(Failure::UpdateRequired(refusal(response).await));
    }
    if !status.is_success() {
        detail(doing, &format!("the server answered {status}"));
        return Err(Failure::Problem(TRY_AGAIN.to_owned()));
    }
    response.json().await.map_err(|error| {
        detail(
            doing,
            &format!("the answer wasn't understood ({})", reason(&error)),
        );
        Failure::Problem(TRY_AGAIN.to_owned())
    })
}

/// What a server that refuses this version as too old says, in its words (DesktopUpdates.cs).
async fn refusal(response: Response) -> String {
    match response.json::<Refusal>().await {
        Ok(refusal) => refusal.problem,
        Err(_) => "Update needed. Install a newer SwiftChart.".to_owned(),
    }
}

/// How a 401 ended things: an administrator revoked the sign-in, its 12 hours are over, or else the session is over.
fn ending(response: &Response) -> Ending {
    if revoked(response) {
        Ending::Revoked
    } else if sign_in_ended(response) {
        Ending::SignIn
    } else {
        Ending::Session
    }
}

/// What a request a person asked for, or a round, says of how a 401 ended things: `to` is what they were for, "sync".
fn ending_words(ending: Ending, to: &str) -> String {
    match ending {
        Ending::Revoked => REVOKED.to_owned(),
        Ending::SignIn => format!("Sign-in expired. Sign in again to {to}."),
        Ending::Session => format!("The session ended. Sign in again to {to}."),
    }
}

/// A 401 that says the token was refused only because the sign-in's 12 hours are over.
fn sign_in_ended(response: &Response) -> bool {
    response
        .headers()
        .get(SIGN_IN_HEADER)
        .is_some_and(|value| value == "ended")
}

/// A 401 that says an administrator revoked the sign-in: the remote wipe's marker, and the only thing that leads to it.
fn revoked(response: &Response) -> bool {
    response
        .headers()
        .get(SIGN_IN_HEADER)
        .is_some_and(|value| value == "revoked")
}

/// What a round or a download says when the server answers with the remote wipe's marker, until main.rs has deleted
/// everything and the window says so.
const REVOKED: &str = "Sign-in revoked by an administrator.";

/// The innermost cause, which names what actually went wrong: "Connection refused", an untrusted certificate.
fn reason(error: &reqwest::Error) -> String {
    let mut cause: &dyn std::error::Error = error;
    while let Some(source) = cause.source() {
        cause = source;
    }
    cause.to_string()
}

/// The desktop sync tests: also TC-UC8-06 (NFR-10). CI's desktop job (.github/workflows/ci.yml) runs them on macOS and
/// Windows, the team's two platforms.
#[cfg(test)]
pub(crate) mod tests {
    use std::io::{BufRead, BufReader, Write};
    use std::net::TcpListener;
    use std::path::Path;
    use std::sync::Arc;

    use keyring_core::api::CredentialStoreApi;
    use keyring_core::mock;
    use serde_json::{Value, json};

    use super::*;
    use crate::test_support::{
        FakeServer, HANG_UP, REVOKED_STATUS, Request, SIGN_IN_ENDED, nothing_there, read_request,
    };

    /// Pulls return one phrase and watermark 42; pushes apply every change.
    pub(super) fn server_that_applies(request: &Request) -> (u16, String) {
        let (method, _, body) = request;
        if method.starts_with("GET") {
            return (200, json!({ "watermark": "42", "quickTexts": [phrase("00000000-0000-7000-8000-000000000001", ".pulled", 1)] }).to_string());
        }
        let push: Value = serde_json::from_str(body).unwrap();
        let results: Vec<Value> = push["operations"]
            .as_array()
            .unwrap()
            .iter()
            .map(|operation| {
                let version = operation["baseVersion"].as_i64().unwrap_or(0) + 1;
                let mut saved = phrase(
                    operation["id"].as_str().unwrap(),
                    operation["shortcut"].as_str().unwrap(),
                    version,
                );
                saved["body"] = operation["body"].clone();
                json!({ "key": operation["key"], "outcome": "applied", "quickText": saved })
            })
            .collect();
        (200, json!({ "results": results }).to_string())
    }

    fn phrase(id: &str, shortcut: &str, version: i64) -> Value {
        json!({ "id": id, "shortcut": shortcut, "body": "Text", "version": version, "updatedAt": "2026-10-07T00:00:00+00:00" })
    }

    pub(crate) fn memory_store() -> Mutex<Store> {
        Mutex::new(Store::open(Path::new(":memory:"), &[7; 32]).unwrap())
    }

    /// The session a sign-in returns, as the tests' servers send it.
    pub(crate) fn session() -> Value {
        json!({ "token": "the-token", "displayName": "Dr. Example", "expiresAt": "2026-11-26T12:34:56.789Z" })
    }

    /// A credential store in memory, so the tests never touch the real one; holding `session`, if any.
    pub(crate) fn credentials(session: Option<Value>) -> Arc<mock::Store> {
        let credentials = mock::Store::new().unwrap();
        if let Some(session) = session {
            saved_entry(&credentials)
                .set_password(&session.to_string())
                .unwrap();
        }
        credentials
    }

    /// The entry the client keeps its session in.
    fn saved_entry(credentials: &mock::Store) -> Entry {
        credentials
            .build(crate::key::SERVICE, "server-session", None)
            .unwrap()
    }

    /// The session kept in `credentials`, if any.
    pub(crate) fn saved(credentials: &mock::Store) -> Option<Value> {
        let json = saved_entry(credentials).get_password().ok()?;
        Some(serde_json::from_str(&json).unwrap())
    }

    pub(crate) fn client_with(servers: &[&str], credentials: &mock::Store) -> Sync {
        Sync::new(
            servers.iter().map(|server| (*server).to_owned()).collect(),
            saved_entry(credentials),
            "0.2.0",
        )
        .unwrap()
    }

    /// Signed in.
    fn client(servers: &[&str]) -> Sync {
        client_with(servers, &credentials(Some(session())))
    }

    /// TC-UC8-01 (FR-24), client side: once a server answers, a round brings back what changed and sends what waited
    /// in the outbox. The clinical draft push it makes is TC-UC8-01's server side, DesktopSignInTests.cs.
    #[tokio::test]
    async fn a_round_pulls_then_sends_the_outbox() {
        let server = FakeServer::start(server_that_applies);
        let store = memory_store();
        store::lock(&store).add(".mine", "Added here").unwrap();

        let first = client(&[&server.url]).round(&store).await;
        let second = client(&[&server.url]).round(&store).await;

        assert_eq!(
            first,
            Report {
                server: Some(server.url.clone()),
                problem: None
            }
        );
        assert_eq!(second, first);
        let paths: Vec<_> = server
            .requests()
            .into_iter()
            .map(|(path, _, _)| path)
            .collect();
        assert_eq!(
            paths,
            [
                format!("GET {PATH}?since=0"),
                format!("POST {PATH}"),
                format!("GET {PATH}?since=42")
            ]
        );

        let local = store::lock(&store);
        assert!(local.pending(10).unwrap().is_empty());
        let phrases: Vec<_> = local
            .phrases()
            .unwrap()
            .into_iter()
            .map(|phrase| (phrase.shortcut, phrase.pending))
            .collect();
        assert_eq!(
            phrases,
            [(".mine".to_owned(), false), (".pulled".to_owned(), false)]
        );
        assert_eq!(local.watermark().unwrap(), "42");
    }

    #[tokio::test]
    async fn a_server_that_cant_be_reached_is_skipped() {
        let server = FakeServer::start(server_that_applies);
        let store = memory_store();

        let report = client(&[&nothing_there(), &server.url]).round(&store).await;

        assert_eq!(
            report,
            Report {
                server: Some(server.url.clone()),
                problem: None
            }
        );
    }

    #[tokio::test]
    async fn with_no_server_changes_wait_in_the_outbox() {
        let store = memory_store();
        store::lock(&store).add(".mine", "Added offline").unwrap();
        let address = nothing_there();

        let report = client(&[&address]).round(&store).await;

        assert_eq!(report.server, None);
        assert_eq!(report.problem.as_deref(), Some("Offline."));
        assert_eq!(store::lock(&store).pending(10).unwrap().len(), 1);
    }

    #[tokio::test]
    async fn a_server_that_hangs_up_counts_as_unreachable() {
        let server = FakeServer::start(|_| (HANG_UP, String::new()));
        let store = memory_store();

        let report = client(&[&server.url]).round(&store).await;

        assert_eq!(report.server, None);
        assert_eq!(report.problem.as_deref(), Some("Offline."));
    }

    /// The cloud app answers 503 to a push when it can't reach the on-prem app.
    #[tokio::test]
    async fn changes_a_server_cant_take_wait_in_the_outbox() {
        let server = FakeServer::start(|request| {
            if request.0.starts_with("GET") {
                server_that_applies(request)
            } else {
                (503, "{}".to_owned())
            }
        });
        let store = memory_store();
        store::lock(&store).add(".mine", "Waiting").unwrap();

        let report = client(&[&server.url]).round(&store).await;

        assert_eq!(report.server.as_deref(), Some(server.url.as_str()));
        assert_eq!(report.problem.as_deref(), Some("Try again."));
        let local = store::lock(&store);
        assert_eq!(local.pending(10).unwrap().len(), 1);
        assert_eq!(local.watermark().unwrap(), "42", "the pull still counts");
    }

    #[tokio::test]
    async fn the_outbox_goes_in_batches_the_server_takes() {
        let server = FakeServer::start(server_that_applies);
        let store = memory_store();
        for n in 0..150 {
            store::lock(&store).add(&format!(".p{n}"), "Text").unwrap();
        }

        client(&[&server.url]).round(&store).await;

        let sizes: Vec<_> = server
            .requests()
            .into_iter()
            .filter(|(path, _, _)| path.starts_with("POST"))
            .map(|(_, _, body)| {
                serde_json::from_str::<Value>(&body).unwrap()["operations"]
                    .as_array()
                    .unwrap()
                    .len()
            })
            .collect();
        assert_eq!(sizes, [100, 50]);
        assert!(store::lock(&store).pending(10).unwrap().is_empty());
    }

    #[tokio::test]
    async fn every_request_carries_the_session() {
        let server = FakeServer::start(server_that_applies);
        let store = memory_store();
        store::lock(&store).add(".mine", "Added here").unwrap();

        client(&[&server.url]).round(&store).await;

        let sent: Vec<_> = server
            .requests()
            .into_iter()
            .map(|(path, authorization, _)| (path, authorization))
            .collect();
        let bearer = Some("Bearer the-token".to_owned());
        assert_eq!(
            sent,
            [
                (format!("GET {PATH}?since=0"), bearer.clone()),
                (format!("POST {PATH}"), bearer)
            ]
        );
    }

    #[tokio::test]
    async fn signed_out_a_round_sends_nothing() {
        let server = FakeServer::start(server_that_applies);
        let store = memory_store();
        store::lock(&store).add(".mine", "Added here").unwrap();

        let report = client_with(&[&server.url], &credentials(None))
            .round(&store)
            .await;

        assert_eq!(
            report,
            Report {
                server: None,
                problem: Some("Signed out.".to_owned())
            }
        );
        assert!(server.requests().is_empty());
        assert_eq!(store::lock(&store).pending(10).unwrap().len(), 1);
    }

    /// The server answers 401 when the session has expired or ended, or the account is locked out. Since step 20's final
    /// review the session is ended here, not forgotten: it opens nothing, and its token is kept for a later revocation to
    /// reach; the next round only presents it, and applies nothing.
    #[tokio::test]
    async fn a_refused_session_is_ended_and_its_token_kept() {
        let refuses = FakeServer::start(|_| (401, "{}".to_owned()));
        let applies = FakeServer::start(server_that_applies);
        let store = memory_store();
        store::lock(&store).add(".mine", "Waiting").unwrap();
        let credentials = credentials(Some(session()));
        let client = client_with(&[&refuses.url, &applies.url], &credentials);

        let report = client.round(&store).await;
        let next = client.round(&store).await;

        assert_eq!(
            report,
            Report {
                server: Some(refuses.url.clone()),
                problem: Some("The session ended. Sign in again to sync.".to_owned())
            }
        );
        assert!(
            applies.requests().is_empty(),
            "not tried with a refused token"
        );
        let mut ended = session();
        ended["ended"] = json!(true);
        assert_eq!(saved(&credentials), Some(ended), "kept, and ended");
        assert!(client.session_ended());
        assert_eq!(client.account().as_deref(), Some("Dr. Example"));
        assert_eq!(client.take_ending(), Some(Ending::Session));
        assert_eq!(next.problem.as_deref(), Some(ENDED));
        assert_eq!(
            refuses.requests()[1],
            (
                format!("GET {PROBE}"),
                Some("Bearer the-token".to_owned()),
                String::new()
            ),
            "only presented"
        );
        assert_eq!(refuses.requests().len(), 2);
        assert!(applies.requests().is_empty());
        assert_eq!(
            store::lock(&store).pending(10).unwrap().len(),
            1,
            "the change stays here"
        );
    }

    /// TC-UC7-12 (proposed FR-69): only the remote wipe's marker leads to the wipe. A round answered with it keeps the
    /// session (deleted last, by main.rs) and says so, sending nothing more; so do a chart download and the lock's check
    /// of the password. Beside it, a plain 401 ends the session, keeping its token, the 12-hour marker keeps it for a full
    /// sign-in, and a 426, which a server below whose minimum version this app is answers, is a problem like any other.
    #[tokio::test]
    async fn only_the_revoked_marker_leads_to_the_wipe() {
        let store = memory_store();
        store::lock(&store).add(".mine", "Waiting").unwrap();
        let answering = |status: u16| {
            let server = FakeServer::start(move |_| (status, "{}".to_owned()));
            let credentials = credentials(Some(offline_session()));
            let client = client_with(&[&server.url], &credentials);
            (server, credentials, client)
        };

        let (server, credentials, client) = answering(REVOKED_STATUS);
        let report = client.round(&store).await;
        assert_eq!(report.problem.as_deref(), Some(REVOKED));
        assert_eq!(client.take_ending(), Some(Ending::Revoked));
        assert_eq!(
            saved(&credentials),
            Some(offline_session()),
            "kept until the wipe"
        );
        assert_eq!(server.requests().len(), 1, "nothing sent after the answer");
        let Err(problem) = client.download_panel().await else {
            panic!("a download with a revoked sign-in");
        };
        assert_eq!(problem, REVOKED);
        assert_eq!(client.take_ending(), Some(Ending::Revoked));
        assert_eq!(client.unlock("a password").await, Unlock::Revoked);
        assert_eq!(client.take_ending(), Some(Ending::Revoked));

        for (status, ending, kept) in [
            (401, Some(Ending::Session), true),
            (SIGN_IN_ENDED, Some(Ending::SignIn), true),
            (426, None, true),
        ] {
            let (_server, credentials, client) = answering(status);
            client.round(&store).await;
            assert_eq!(client.take_ending(), ending, "{status}");
            assert_eq!(saved(&credentials).is_some(), kept, "{status}");
        }
        assert_eq!(store::lock(&store).pending(10).unwrap().len(), 1);
    }

    /// TC-UC8-12 (proposed FR-70): every request says the app's version, and a server that refuses it as too old (426)
    /// is a problem in its own words, for a round and a chart download, which keeps the session and tells main.rs to
    /// check for the update; nothing else does.
    #[tokio::test]
    async fn a_server_that_refuses_this_version_says_why_and_asks_for_the_update() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let heard = Arc::new(Mutex::new(Vec::new()));
        let seen = Arc::clone(&heard);
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let mut stream = stream.unwrap();
                let mut head = String::new();
                let mut reader = BufReader::new(&stream);
                loop {
                    let mut line = String::new();
                    reader.read_line(&mut line).unwrap();
                    if line.trim().is_empty() {
                        break;
                    }
                    head.push_str(&line.to_ascii_lowercase());
                }
                seen.lock().unwrap().push(head);
                let body = r#"{"problem":"Update needed. Install SwiftChart 0.3.0 or later."}"#;
                write!(
                    stream,
                    "HTTP/1.1 426 Upgrade Required\r\nEhr-Desktop-Minimum: 0.3.0\r\nContent-Type: application/json\r\n\
                     Content-Length: {}\r\nConnection: close\r\n\r\n{body}",
                    body.len()
                )
                .unwrap();
            }
        });
        let store = memory_store();
        let credentials = credentials(Some(offline_session()));
        let client = client_with(&[&url], &credentials);

        let report = client.round(&store).await;
        let problem = "Update needed. Install SwiftChart 0.3.0 or later.";
        assert_eq!(report.problem.as_deref(), Some(problem));
        assert!(client.take_update_required());
        assert!(!client.take_update_required(), "once");
        let Err(download) = client.download_panel().await else {
            panic!("a download refused for the version");
        };
        assert_eq!(download, problem);
        assert!(client.take_update_required());
        assert_eq!(client.take_ending(), None);
        assert_eq!(saved(&credentials), Some(offline_session()));
        assert!(
            heard
                .lock()
                .unwrap()
                .iter()
                .all(|head| head.contains("ehr-desktop-version: 0.2.0"))
        );
    }

    /// Step 20's final review, the defect: an account disabled, or its password or authenticator changed, before an
    /// administrator revokes it. The token is refused plainly first: the session ends here and opens nothing, and its
    /// token is kept. The administrator then revokes it, and the next round, presenting the token, hears so, and the
    /// wipe follows (main.rs). Nothing is ever forgotten in between.
    #[tokio::test]
    async fn a_revocation_made_after_the_session_ended_still_reaches_it() {
        let answers = Arc::new(Mutex::new(0));
        let counted = Arc::clone(&answers);
        let server = FakeServer::start(move |_| {
            let mut answered = counted.lock().unwrap();
            *answered += 1;
            (
                if *answered == 1 { 401 } else { REVOKED_STATUS },
                "{}".to_owned(),
            )
        });
        let store = memory_store();
        let credentials = credentials(Some(offline_session()));
        let client = client_with(&[&server.url], &credentials);

        client.round(&store).await;
        assert_eq!(client.take_ending(), Some(Ending::Session));
        assert!(
            !client.offline_available(),
            "an ended session opens nothing"
        );
        assert_eq!(
            client.with_clinician(None, |_| Ok(())),
            Err(ENDED.to_owned())
        );

        client.round(&store).await;
        assert_eq!(client.take_ending(), Some(Ending::Revoked));
        assert!(saved(&credentials).is_some(), "kept until the wipe ends");
    }

    /// Step 20's final review: an ended session is forgotten when the person signs out here, or replaced by a new full
    /// sign-in; a sign-out the server answers with the remote wipe's marker is told to main.rs, which wipes, the session
    /// kept until then.
    #[tokio::test]
    async fn an_ended_session_goes_at_a_sign_out_or_a_new_sign_in() {
        let mut ended = offline_session();
        ended["ended"] = json!(true);

        let refuses = FakeServer::start(|_| (401, "{}".to_owned()));
        let credentials_out = credentials(Some(ended.clone()));
        let out = client_with(&[&refuses.url], &credentials_out);
        assert_eq!(out.sign_out().await, Ok(()));
        assert_eq!(saved(&credentials_out), None);
        assert_eq!(out.take_ending(), None);

        let signs_in = FakeServer::start(|_| (200, session().to_string()));
        let credentials_in = credentials(Some(ended.clone()));
        let again = client_with(&[&signs_in.url], &credentials_in);
        assert!(again.session_ended());
        again
            .sign_in("clinician@example.com", "a password", "123456")
            .await
            .unwrap();
        assert_eq!(saved(&credentials_in), Some(session()));
        assert!(!again.session_ended());

        let revoked = FakeServer::start(|_| (REVOKED_STATUS, "{}".to_owned()));
        let credentials_revoked = credentials(Some(ended.clone()));
        let wiped = client_with(&[&revoked.url], &credentials_revoked);
        assert_eq!(wiped.sign_out().await, Ok(()));
        assert_eq!(wiped.take_ending(), Some(Ending::Revoked));
        assert_eq!(saved(&credentials_revoked), Some(ended));
    }

    /// Step 20's re-check: an ended session's probe goes on to the next server when one answers 5xx, as a round does, so
    /// a revocation reaches it through the cloud app while the clinic's server answers 503.
    #[tokio::test]
    async fn an_ended_sessions_probe_goes_past_a_server_that_cant_answer() {
        let failing = FakeServer::start(|_| (503, "{}".to_owned()));
        let revoking = FakeServer::start(|_| (REVOKED_STATUS, "{}".to_owned()));
        let mut ended = offline_session();
        ended["ended"] = json!(true);
        let credentials = credentials(Some(ended));
        let client = client_with(
            &[&nothing_there(), &failing.url, &revoking.url],
            &credentials,
        );

        let report = client.round(&memory_store()).await;

        assert_eq!(client.take_ending(), Some(Ending::Revoked));
        assert_eq!(report.server.as_deref(), Some(revoking.url.as_str()));
        assert_eq!(failing.requests().len(), 1);
    }

    /// Step 20's final review: a redirect is an answer from another host, and is never followed, so the remote wipe's
    /// marker can come only from the servers named.
    #[tokio::test]
    async fn a_redirect_to_another_host_is_never_followed() {
        let elsewhere = FakeServer::start(|_| (REVOKED_STATUS, "{}".to_owned()));
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let target = elsewhere.url.clone();
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let mut stream = stream.unwrap();
                let _ = read_request(&stream);
                write!(
                    stream,
                    "HTTP/1.1 307 Temporary Redirect\r\nLocation: {target}{PATH}\r\nContent-Length: 0\r\n\
                     Connection: close\r\n\r\n"
                )
                .unwrap();
            }
        });
        let store = memory_store();
        let signed_in = credentials(Some(offline_session()));
        let client = client_with(&[&url], &signed_in);

        client.round(&store).await;
        let mut ended = offline_session();
        ended["ended"] = json!(true);
        let ended_credentials = credentials(Some(ended));
        let ended_client = client_with(&[&url], &ended_credentials);
        ended_client.round(&store).await;

        assert_eq!(client.take_ending(), None);
        assert_eq!(ended_client.take_ending(), None);
        assert!(elsewhere.requests().is_empty(), "never asked");
    }

    /// A session with offline charts, signed in a while ago.
    pub(crate) fn offline_session() -> Value {
        let mut session = session();
        session["offlineAccess"] = json!({ "clinicianId": "018f0000-0000-7000-8000-0000000000c1", "expiresUnixSeconds": 4_102_444_800u64 });
        session
    }

    /// A request is on its way with the first sign-in's token when the same person signs in again; then the server
    /// answers the old request 401 with `marker` ("ended" or "revoked"). Returns the client, after both, and its
    /// credential store.
    async fn an_old_token_refused_after_a_fresh_sign_in(
        marker: &'static str,
    ) -> (Sync, Arc<mock::Store>) {
        let (heard, mut hearing) = tokio::sync::mpsc::unbounded_channel();
        let (go, going) = std::sync::mpsc::channel::<()>();
        let going = Arc::new(Mutex::new(going));
        // A connection each, on threads of their own, so the sign-in is answered while the old request waits.
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let (heard, going) = (heard.clone(), Arc::clone(&going));
                std::thread::spawn(move || {
                    let stream = stream.unwrap();
                    let request = read_request(&stream);
                    let (status, header, body) =
                        if request.0.starts_with("POST /api/desktop/sign-in") {
                            let mut fresh = offline_session();
                            fresh["token"] = json!("the-fresh-token");
                            ("200 OK", String::new(), fresh.to_string())
                        } else {
                            heard.send(()).unwrap();
                            going.lock().unwrap().recv().unwrap();
                            (
                                "401 Unauthorized",
                                format!("Ehr-Sign-In: {marker}\r\n"),
                                "{}".to_owned(),
                            )
                        };
                    write!(
                        &stream,
                        "HTTP/1.1 {status}\r\n{header}Content-Type: application/json\r\nContent-Length: {}\r\n\
                         Connection: close\r\n\r\n{body}",
                        body.len()
                    )
                    .unwrap();
                });
            }
        });
        let credentials = credentials(Some(offline_session()));
        let client = client_with(&[&url], &credentials);

        let (asked, ()) = tokio::join!(client.get::<Value>("check", "/api/check"), async {
            hearing.recv().await.unwrap();
            client
                .sign_in("clinician@example.com", "synthetic", "123456")
                .await
                .unwrap();
            go.send(()).unwrap();
        });

        assert!(
            matches!(asked, Err(request::Failure::Stopped(_))),
            "{asked:?}"
        );
        (client, credentials)
    }

    /// The 12-hour marker for a token a fresh sign-in has replaced says nothing of the fresh one: the lock isn't told,
    /// and the fresh session stays, open.
    #[tokio::test]
    async fn an_ended_marker_for_a_replaced_token_is_ignored() {
        let (client, credentials) = an_old_token_refused_after_a_fresh_sign_in("ended").await;

        assert_eq!(client.take_ending(), None);
        assert_eq!(saved(&credentials).unwrap()["token"], "the-fresh-token");
        assert!(!client.session_ended());
        assert!(client.offline_available());
    }

    /// The remote wipe's marker is told whatever token it refused: the account was revoked, and a sign-in made since,
    /// even a moment ago, must not keep this computer's copy from being deleted (main.rs, wipe.rs).
    #[tokio::test]
    async fn a_revoked_marker_for_a_replaced_token_still_wipes() {
        let (client, credentials) = an_old_token_refused_after_a_fresh_sign_in("revoked").await;

        assert_eq!(client.take_ending(), Some(Ending::Revoked));
        assert_eq!(
            saved(&credentials).unwrap()["token"],
            "the-fresh-token",
            "kept until the wipe"
        );
    }

    /// An administrator's session, whose roles don't include "Clinician": a round syncs quick text and asks nothing of
    /// the routes the server keeps to clinicians (the offline charts, drafts and recordings), even with a chart, a
    /// draft and a recording kept here under the account; a download asks nothing either. The lock still takes the
    /// session, for its 30 days.
    #[tokio::test]
    async fn a_session_without_clinician_access_makes_no_clinician_only_requests() {
        let account = Uuid::now_v7();
        let patient = Uuid::now_v7();
        let store = memory_store();
        {
            let mut local = store::lock(&store);
            local
                .replace_panel(
                    account,
                    &[Chart {
                        id: patient,
                        name: "Synthetic Patient".to_owned(),
                        mrn: "SYN1".to_owned(),
                        birth_date: "1980-01-01".to_owned(),
                        gender: "unknown".to_owned(),
                        allergies: vec![],
                        medications: vec![],
                        conditions: vec![],
                        visits: vec![],
                        sensitive_not_kept: 0,
                        allergy_status: None,
                        notes: vec![],
                        clinic_time_zone: None,
                        latest_vitals: None,
                        family_name: None,
                        given_name: None,
                    }],
                )
                .unwrap();
            local
                .save_clinical_draft(account, patient, "Synthetic draft")
                .unwrap();
            local
                .save_recording(account, patient, "audio/webm;codecs=opus", b"abcde")
                .unwrap();
            local.add(".mine", "Added here").unwrap();
        }
        let mut admin = session();
        admin["offlineAccess"] =
            json!({ "clinicianId": account, "expiresUnixSeconds": 4_102_444_800u64 });
        admin["roles"] = json!(["Admin"]);
        let server = FakeServer::start(|request| {
            if request.0.contains(PATH) {
                server_that_applies(request)
            } else {
                (403, "{}".to_owned())
            }
        });
        let client = client_with(&[&server.url], &credentials(Some(admin)));

        let report = client.round(&store).await;
        let downloaded = client.download_panel().await;

        assert_eq!(
            report,
            Report {
                server: Some(server.url.clone()),
                problem: None
            }
        );
        let requests: Vec<_> = server
            .requests()
            .into_iter()
            .map(|(method, _, _)| method)
            .collect();
        assert_eq!(requests.len(), 2, "{requests:?}");
        assert!(
            requests.iter().all(|method| method.contains(PATH)),
            "{requests:?}"
        );
        assert_eq!(downloaded.err().as_deref(), Some(NOT_A_CLINICIAN));
        assert!(!client.is_clinician());
        assert!(!client.offline_available());
        assert_eq!(
            client.with_clinician(None, Ok).err().as_deref(),
            Some(NOT_A_CLINICIAN)
        );
        assert_eq!(client.with_account(None, Ok), Ok(account));
        assert_eq!(client.account_id(), Some(account));
        assert!(client.offline_until().is_some());
    }

    /// A session is a clinician's when its roles say so, with an administrator's too, or when it says nothing of roles,
    /// as a session from an older server, which signed in clinicians only, doesn't.
    #[test]
    fn whose_session_is_a_clinicians() {
        for (roles, clinician) in [
            (None, true),
            (Some(json!(["Clinician"])), true),
            (Some(json!(["Admin", "Clinician"])), true),
            (Some(json!(["Admin"])), false),
            (Some(json!([])), false),
        ] {
            let mut signed_in = offline_session();
            if let Some(roles) = &roles {
                signed_in["roles"] = roles.clone();
            }
            let client = client_with(&[], &credentials(Some(signed_in)));
            assert_eq!(client.is_clinician(), clinician, "{roles:?}");
            assert_eq!(client.offline_available(), clinician, "{roles:?}");
        }
        assert!(
            !client_with(&[], &credentials(None)).is_clinician(),
            "signed out"
        );
    }

    /// TC-UC8-08 (proposed FR-68, FR-24): a token refused because the sign-in's 12 hours are over keeps the session and
    /// the offline charts open on this computer, says a sign-in is needed, and tells the lock once; nothing is sent.
    #[tokio::test]
    async fn an_ended_sign_in_keeps_the_session_and_says_so() {
        let server = FakeServer::start(|_| (SIGN_IN_ENDED, "{}".to_owned()));
        let store = memory_store();
        store::lock(&store).add(".mine", "Waiting").unwrap();
        let credentials = credentials(Some(offline_session()));
        let client = client_with(&[&server.url], &credentials);

        let report = client.round(&store).await;

        assert_eq!(report.server.as_deref(), Some(server.url.as_str()));
        assert!(
            report
                .problem
                .unwrap()
                .starts_with("Sign-in expired. Sign in again")
        );
        assert_eq!(client.take_ending(), Some(Ending::SignIn));
        assert_eq!(client.take_ending(), None, "once");
        assert_eq!(saved(&credentials), Some(offline_session()));
        assert!(client.offline_available());
        assert_eq!(store::lock(&store).pending(10).unwrap().len(), 1);
        let Err(problem) = client.download_panel().await else {
            panic!("a download with an ended sign-in");
        };
        assert!(problem.starts_with("Sign-in expired. Sign in again to download charts"));
        assert_eq!(client.take_ending(), Some(Ending::SignIn));
        assert!(client.offline_available());
    }

    /// TC-UC7-10 (proposed FR-68): the lock's password goes to the first server that can check it, with the session's
    /// token and nothing else; a server's no stands, and the next isn't asked; one that can't check it (a 5xx) is
    /// passed over; with none, the answer says to check it on this computer.
    #[tokio::test]
    async fn the_lock_asks_the_server_and_its_no_stands() {
        let accepts = FakeServer::start(|_| (204, String::new()));
        let refuses =
            FakeServer::start(|_| (403, json!({ "problem": "Wrong password." }).to_string()));
        let cant = FakeServer::start(|_| (503, "{}".to_owned()));
        let hangs_up = FakeServer::start(|_| (HANG_UP, String::new()));

        assert_eq!(
            client(&[&accepts.url]).unlock("a password").await,
            Unlock::Unlocked
        );
        assert_eq!(
            accepts.requests(),
            [(
                format!("POST {UNLOCK}"),
                Some("Bearer the-token".to_owned()),
                json!({ "password": "a password" }).to_string()
            )]
        );
        assert_eq!(
            client(&[&refuses.url, &accepts.url])
                .unlock("a guess")
                .await,
            Unlock::Refused("Wrong password.".to_owned())
        );
        assert_eq!(accepts.requests().len(), 1, "not asked after a no");
        assert_eq!(
            client(&[&cant.url, &accepts.url])
                .unlock("a password")
                .await,
            Unlock::Unlocked
        );
        assert_eq!(
            client(&[&nothing_there(), &hangs_up.url, &cant.url])
                .unlock("a password")
                .await,
            Unlock::Unreachable
        );
        assert_eq!(
            client_with(&[&accepts.url], &credentials(None))
                .unlock("a password")
                .await,
            Unlock::SessionOver
        );
    }

    /// TC-UC7-10: the server's word on the session reaches the lock: the 12-hour end keeps the session, any other 401
    /// forgets it.
    #[tokio::test]
    async fn the_lock_hears_how_the_server_ended_things() {
        let ended = FakeServer::start(|_| (SIGN_IN_ENDED, "{}".to_owned()));
        let over = FakeServer::start(|_| (401, "{}".to_owned()));

        let credentials_kept = credentials(Some(session()));
        let kept = client_with(&[&ended.url], &credentials_kept);
        assert_eq!(kept.unlock("a password").await, Unlock::SignInEnded);
        assert_eq!(kept.take_ending(), Some(Ending::SignIn));
        assert_eq!(saved(&credentials_kept), Some(session()));

        let credentials_gone = credentials(Some(session()));
        let gone = client_with(&[&over.url], &credentials_gone);
        assert_eq!(gone.unlock("a password").await, Unlock::SessionOver);
        assert_eq!(gone.take_ending(), Some(Ending::Session));
        assert!(gone.session_ended(), "ended, its token kept");
    }

    /// TC-UC7-10: the lock's full sign-in says whether a server refused it, which stands, or none could complete it.
    #[tokio::test]
    async fn a_sign_in_says_whether_it_was_refused_or_couldnt_be_made() {
        let refuses = FakeServer::start(|_| {
            (
                401,
                json!({ "problem": "Wrong email, password or code." }).to_string(),
            )
        });
        let cant = FakeServer::start(|_| {
            (
                503,
                "Not saved. The clinic's server can't be reached.".to_owned(),
            )
        });
        let client = |server: &str| client_with(&[server], &credentials(None));

        assert_eq!(
            client(&refuses.url)
                .sign_in_answer("clinician@example.com", "a guess", "123456")
                .await,
            Err(SignInFailure::Refused(
                "Wrong email, password or code.".to_owned()
            ))
        );
        assert!(matches!(
            client(&cant.url)
                .sign_in_answer("clinician@example.com", "a password", "123456")
                .await,
            Err(SignInFailure::Unreachable(_))
        ));
        assert!(matches!(
            client(&nothing_there())
                .sign_in_answer("clinician@example.com", "a password", "123456")
                .await,
            Err(SignInFailure::Unreachable(_))
        ));
    }

    /// The final review of step 19a: a server named over plain HTTP is refused in a release build, which is how
    /// from_environment reads the list there, so nothing on this computer can stand in for a server unauthenticated.
    #[test]
    fn a_release_build_takes_https_servers_only() {
        let list = "https://ehr.example.com:8443, http://127.0.0.1:9";
        assert!(
            parse_servers(list, true)
                .unwrap_err()
                .contains("http://127.0.0.1:9")
        );
        assert_eq!(
            parse_servers(
                "https://ehr.example.com:8443,,https://ehr-remote.example.com:9443",
                true
            ),
            Ok(vec![
                "https://ehr.example.com:8443".to_owned(),
                "https://ehr-remote.example.com:9443".to_owned()
            ])
        );
        assert_eq!(
            parse_servers(list, false).unwrap().len(),
            2,
            "development builds"
        );
    }

    /// The expansion plan's step 20: a release build uses the servers it was built for whatever EHR_SYNC_SERVERS says, so
    /// nobody can start it pointing at a server of theirs; a development build takes the variable when it's set.
    #[test]
    fn a_release_build_uses_only_its_built_in_servers() {
        let elsewhere = || Some("https://someone-else.example.net".to_owned());
        assert_eq!(servers_for(elsewhere(), true), BUILT_IN_SERVERS);
        assert_eq!(servers_for(None, true), BUILT_IN_SERVERS);
        assert_eq!(
            servers_for(elsewhere(), false),
            "https://someone-else.example.net"
        );
        assert_eq!(servers_for(None, false), BUILT_IN_SERVERS);
        assert!(parse_servers(BUILT_IN_SERVERS, true).is_ok());
    }

    /// The server answers 403 when the token's account may not have what was asked for (a clinician's patient data, or
    /// anything for an account that is neither a clinician nor an administrator).
    #[tokio::test]
    async fn a_forbidden_round_keeps_the_session() {
        let server = FakeServer::start(|_| (403, "{}".to_owned()));
        let store = memory_store();
        let credentials = credentials(Some(session()));
        let client = client_with(&[&server.url], &credentials);

        let report = client.round(&store).await;

        assert_eq!(report.problem.as_deref(), Some("Try again."));
        assert_eq!(client.account().as_deref(), Some("Dr. Example"));
        assert_eq!(saved(&credentials), Some(session()));
    }

    /// A round that ends with a 401 after the person has signed out and in again leaves the new session alone.
    #[test]
    fn a_session_signed_in_since_is_kept() {
        let credentials = credentials(Some(session()));
        let client = client_with(&[], &credentials);

        client.forget("an-earlier-token").unwrap();

        assert_eq!(client.account().as_deref(), Some("Dr. Example"));
        assert_eq!(saved(&credentials), Some(session()));
    }

    #[tokio::test]
    async fn signing_in_keeps_the_session() {
        let server = FakeServer::start(|_| (200, session().to_string()));
        let credentials = credentials(None);
        let client = client_with(&[&server.url], &credentials);

        let signed_in = client
            .sign_in("clinician@example.com", "a password", "123456")
            .await;

        assert_eq!(signed_in, Ok(()));
        let requests = server.requests();
        assert_eq!(requests.len(), 1);
        let (path, _, body) = &requests[0];
        assert_eq!(path, &format!("POST {SIGN_IN}"));
        assert_eq!(
            serde_json::from_str::<Value>(body).unwrap(),
            json!({
                "email": "clinician@example.com",
                "password": "a password",
                "code": "123456",
                "device": format!("{} desktop", std::env::consts::OS),
            })
        );
        assert_eq!(client.account().as_deref(), Some("Dr. Example"));
        assert_eq!(client.clinic_time_zone(), None, "none from an older server");
        assert_eq!(saved(&credentials), Some(session()));

        let mut zoned = session();
        zoned["clinicTimeZone"] = json!("America/Chicago");
        let answer = zoned.clone();
        let newer = FakeServer::start(move |_| (200, answer.to_string()));
        let kept = self::credentials(None);
        let client = client_with(&[&newer.url], &kept);
        client
            .sign_in("clinician@example.com", "a password", "123456")
            .await
            .unwrap();
        assert_eq!(
            client.clinic_time_zone().as_deref(),
            Some("America/Chicago")
        );
        assert_eq!(saved(&kept), Some(zoned));
    }

    /// The first server to answer decides, so a wrong code is never tried twice.
    #[tokio::test]
    async fn a_refused_sign_in_says_why() {
        for status in [401, 403] {
            let refuses = FakeServer::start(move |_| {
                (
                    status,
                    json!({ "problem": "Wrong email, password or code." }).to_string(),
                )
            });
            let accepts = FakeServer::start(|_| (200, session().to_string()));
            let credentials = credentials(None);
            let client = client_with(&[&refuses.url, &accepts.url], &credentials);

            let signed_in = client
                .sign_in("clinician@example.com", "a password", "123456")
                .await;

            assert_eq!(
                signed_in,
                Err("Wrong email, password or code.".to_owned()),
                "{status}"
            );
            assert!(accepts.requests().is_empty(), "{status}");
            assert_eq!(client.account(), None, "{status}");
            assert_eq!(saved(&credentials), None, "{status}");
        }
    }

    #[tokio::test]
    async fn signing_in_with_no_server_says_so() {
        let address = nothing_there();
        let client = client_with(&[&address], &credentials(None));

        let signed_in = client
            .sign_in("clinician@example.com", "a password", "123456")
            .await;

        assert_eq!(signed_in.unwrap_err(), "Offline.");
    }

    #[tokio::test]
    async fn signing_out_ends_the_session_there_and_here() {
        let server = FakeServer::start(|_| (204, String::new()));
        let credentials = credentials(Some(session()));
        let client = client_with(&[&server.url], &credentials);

        let signed_out = client.sign_out().await;

        assert_eq!(signed_out, Ok(()));
        assert_eq!(
            server.requests(),
            [(
                format!("POST {SIGN_OUT}"),
                Some("Bearer the-token".to_owned()),
                String::new()
            )]
        );
        assert_eq!(client.account(), None);
        assert_eq!(saved(&credentials), None);
    }

    #[tokio::test]
    async fn signing_out_works_offline() {
        let credentials = credentials(Some(session()));
        let client = client_with(&[&nothing_there()], &credentials);

        let signed_out = client.sign_out().await;

        assert_eq!(signed_out, Ok(()));
        assert_eq!(client.account(), None);
        assert_eq!(saved(&credentials), None);
    }

    /// TC-UC8-04 (FR-24, FR-23): a recording made offline waits on the device, and once a server can be reached the
    /// next round uploads it in chunks, stops the transcription session, and turns the transcript that comes back into
    /// a draft in the outbox. The fake server answers as the on-prem app's offline dictation routes do
    /// (`/api/desktop/offline-dictation`, DictationApi.cs), with a chunk size small enough that the audio goes in three
    /// chunks.
    #[tokio::test]
    async fn a_recording_made_offline_is_transcribed_into_a_draft_after_reconnecting() {
        let clinician = Uuid::now_v7();
        let patient = Uuid::now_v7();
        let store = memory_store();
        store::lock(&store)
            .replace_panel(
                clinician,
                &[Chart {
                    id: patient,
                    name: "Synthetic Patient".to_owned(),
                    mrn: "SYN1".to_owned(),
                    birth_date: "1980-01-01".to_owned(),
                    gender: "unknown".to_owned(),
                    allergies: vec![],
                    medications: vec![],
                    conditions: vec![],
                    visits: vec![],
                    sensitive_not_kept: 0,
                    allergy_status: None,
                    notes: vec![],
                    clinic_time_zone: None,
                    latest_vitals: None,
                    family_name: None,
                    given_name: None,
                }],
            )
            .unwrap();
        store::lock(&store)
            .save_recording(clinician, patient, "audio/webm;codecs=opus", b"abcde")
            .unwrap();
        let mut signed_in = session();
        signed_in["offlineAccess"] =
            json!({ "clinicianId": clinician, "expiresUnixSeconds": 4_102_444_800u64 });
        let credentials = credentials(Some(signed_in));

        // Offline: nothing is reached, and the recording stays on the device.
        let offline = client_with(&[&nothing_there()], &credentials)
            .round(&store)
            .await;
        assert_eq!(offline.server, None);
        assert!(
            store::lock(&store)
                .next_recording(clinician)
                .unwrap()
                .is_some()
        );
        assert_eq!(store::lock(&store).clinical_waiting(clinician).unwrap(), 1);

        // Reconnected.
        let transcript = "Synthetic transcript of the offline visit.";
        let server = FakeServer::start(move |(method, _, _)| {
            let route = method
                .split_once('?')
                .map_or(method.as_str(), |(path, _)| path);
            let seq = method
                .split("seq=")
                .nth(1)
                .map(|seq| seq.parse::<u64>().unwrap());
            match route {
                r if r.starts_with(&format!("GET {PATH}")) => (200, json!({ "watermark": "1", "quickTexts": [] }).to_string()),
                "POST /api/desktop/drafts/pull" => (200, json!({ "watermark": "1", "drafts": [] }).to_string()),
                "POST /api/desktop/offline-dictation/start" => (
                    201,
                    json!({ "sessionId": "synthetic-session-0001", "maxSeconds": 600, "maxChunkBytes": 2 }).to_string(),
                ),
                "POST /api/desktop/offline-dictation/synthetic-session-0001/audio" => (
                    200,
                    json!({ "receivedSeq": seq.unwrap(), "audioSeconds": 0.1, "transcript": { "text": "", "final": false, "segments": [] } }).to_string(),
                ),
                "POST /api/desktop/offline-dictation/synthetic-session-0001/stop" => (
                    200,
                    json!({ "transcript": { "text": transcript, "final": true, "segments": [] }, "sorting": "done", "fields": [], "notCarriedOver": [], "provenance": {} }).to_string(),
                ),
                other => panic!("unexpected request {other}"),
            }
        });
        let online = client_with(&[&server.url], &credentials)
            .round(&store)
            .await;

        assert_eq!(
            online,
            Report {
                server: Some(server.url.clone()),
                problem: None
            }
        );
        let dictation: Vec<_> = server
            .requests()
            .into_iter()
            .filter(|(method, _, _)| method.contains("offline-dictation"))
            .collect();
        let routes: Vec<_> = dictation
            .iter()
            .map(|(method, _, _)| {
                method
                    .replace(&patient.to_string(), "{patient}")
                    .replace("/api/desktop/offline-dictation", "")
            })
            .collect();
        assert_eq!(
            routes,
            [
                "POST /start?patient={patient}",
                "POST /synthetic-session-0001/audio?patient={patient}&seq=0",
                "POST /synthetic-session-0001/audio?patient={patient}&seq=1",
                "POST /synthetic-session-0001/audio?patient={patient}&seq=2",
                "POST /synthetic-session-0001/stop?patient={patient}",
            ]
        );
        assert!(
            dictation
                .iter()
                .all(|(_, authorization, _)| authorization.as_deref() == Some("Bearer the-token"))
        );
        let uploaded: String = dictation[1..4]
            .iter()
            .map(|(_, _, body)| body.as_str())
            .collect();
        assert_eq!(uploaded, "abcde");

        let local = store::lock(&store);
        assert!(
            local.next_recording(clinician).unwrap().is_none(),
            "the audio is gone once transcribed"
        );
        let draft = local.clinical_pending(clinician).unwrap().remove(0);
        assert_eq!(draft.patient_id, patient.to_string());
        assert_eq!(draft.body, transcript);
        assert_eq!(draft.base_version, None, "a new draft, waiting to be sent");
    }
}
