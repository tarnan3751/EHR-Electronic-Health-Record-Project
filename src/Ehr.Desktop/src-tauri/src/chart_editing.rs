//! The vital signs and the chart's lists screens' requests (frontend/js/chart-editing/): one command per request of the
//! server's API for them (src/Ehr.Web/Api/Desktop/DesktopChartEditingApi.cs, its JSON in
//! DesktopChartEditingContract.cs, camelCase on the wire), each asked for by the clinician on a screen, never by the
//! background round (sync.rs). The server decides everything: whether the chart is open, what may be written, the rules
//! and words of each form, and what is recorded. Each command checks the lock and that the session is a clinician's
//! before it asks and again once the answer is in, as the patients commands do, so an answer that arrives after the lock
//! or a sign-out gives the page nothing.
//!
//! Nothing of these screens is stored on this computer: the answers go to the page, which draws them and forgets them.
//! With no server, a screen says it needs one; the offline charts (patients.rs) are unchanged. A write is sent once
//! (`Sync::post`): when it isn't confirmed the screen reloads, so the clinician sees whether it was applied.

use std::collections::BTreeMap;
use std::future::Future;

use reqwest::Url;
use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use tauri::{AppHandle, State};
use uuid::Uuid;

use crate::App;
use crate::admin::Failed;
use crate::sync::Sync;
use crate::sync::request::NO_BODY;

/// The patients API, under which these routes are.
const PATIENTS: &str = "/api/desktop/patients";

/// What a command answers for a session that isn't a clinician's, without asking the server.
const NOT_CLINICIAN: &str = "Only a clinician can do this.";

/// What an answer gives the page when the person who asked signed out, or the sign-in changed, while it was on its way.
const SIGNED_OUT: &str = "Signed out.";

/// The three lists, by their name in the API's paths.
const LISTS: [&str; 3] = ["allergies", "medications", "diagnoses"];

/// The kinds of reference code the entry form searches.
const KINDS: [&str; 3] = ["allergen", "medication", "condition"];

/// A set of vital signs to record: the values typed, by LOINC code, and when, on the clinic's clock.
#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct RecordVitals<'a> {
    values: &'a BTreeMap<String, String>,
    taken_at: &'a str,
}

/// The readings of a set chosen to mark entered in error, and why.
#[derive(Serialize, Debug)]
struct MarkInError<'a> {
    chosen: &'a [Uuid],
    reason: &'a str,
}

/// An entry's fields as the entry form sends them (ChartEntryFields): only these reach the server.
#[derive(Serialize, Deserialize, Debug, Default, PartialEq)]
#[serde(rename_all = "camelCase", default)]
pub struct EntryFields {
    name: Option<String>,
    status: Option<String>,
    reaction: Option<String>,
    severity: Option<String>,
    criticality: Option<String>,
    dosage: Option<String>,
    started: Option<String>,
    stopped: Option<String>,
    onset: Option<String>,
    sensitive: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    new_entry_id: Option<Uuid>,
}

fn refused(words: &str) -> Failed {
    Failed::Refused {
        words: words.to_owned(),
        fields: BTreeMap::new(),
    }
}

fn clinician(sync: &Sync, doing: &str) -> Result<(), Failed> {
    if sync.account().is_none() {
        return Err(Failed::Stopped {
            words: format!("Sign in to {doing}."),
        });
    }
    if !sync.is_clinician() {
        return Err(refused(NOT_CLINICIAN));
    }
    Ok(())
}

fn for_the_same_session<T>(sync: &Sync, token: String, value: T) -> Result<T, Failed> {
    if sync.still_signed_in_with(&token) {
        Ok(value)
    } else {
        Err(Failed::Stopped {
            words: SIGNED_OUT.to_owned(),
        })
    }
}

async fn get<T: DeserializeOwned>(sync: &Sync, doing: &str, path: &str) -> Result<T, Failed> {
    clinician(sync, doing)?;
    let answered = sync.get(doing, &format!("{PATIENTS}{path}")).await?;
    for_the_same_session(sync, answered.token, answered.value)
}

async fn post<B: Serialize, T: DeserializeOwned>(
    sync: &Sync,
    doing: &str,
    path: &str,
    body: Option<&B>,
) -> Result<T, Failed> {
    clinician(sync, doing)?;
    let answered = sync.post(doing, &format!("{PATIENTS}{path}"), body).await?;
    for_the_same_session(sync, answered.token, answered.value)
}

/// A path with its query, each value encoded; a value that is None or false is left out.
fn with_query(path: &str, pairs: &[(&str, Option<&str>)]) -> String {
    let mut url = Url::parse("http://query.invalid/").expect("a valid URL");
    {
        let mut query = url.query_pairs_mut();
        for (name, value) in pairs {
            if let Some(value) = value {
                query.append_pair(name, value);
            }
        }
    }
    match url.query() {
        Some(query) if !query.is_empty() => format!("{path}?{query}"),
        _ => path.to_owned(),
    }
}

const fn flag(on: bool) -> Option<&'static str> {
    if on { Some("true") } else { None }
}

fn list_path(list: &str) -> Result<&'static str, Failed> {
    LISTS
        .iter()
        .find(|known| **known == list)
        .copied()
        .ok_or_else(|| refused("That isn't one of the chart's lists."))
}

async fn vitals(
    sync: &Sync,
    patient: Uuid,
    earlier: bool,
    show_errors: bool,
) -> Result<Value, Failed> {
    let path = with_query(
        &format!("/{patient}/vitals"),
        &[
            ("earlier", flag(earlier)),
            ("showErrors", flag(show_errors)),
        ],
    );
    get(sync, "load the vital signs", &path).await
}

async fn record_vitals(
    sync: &Sync,
    patient: Uuid,
    values: &BTreeMap<String, String>,
    taken_at: &str,
) -> Result<Value, Failed> {
    let body = RecordVitals { values, taken_at };
    post(
        sync,
        "record the vital signs",
        &format!("/{patient}/vitals"),
        Some(&body),
    )
    .await
}

async fn vital_set(sync: &Sync, patient: Uuid, at: &str) -> Result<Value, Failed> {
    let path = with_query(&format!("/{patient}/vitals/set"), &[("at", Some(at))]);
    get(sync, "load the set", &path).await
}

async fn mark_in_error(
    sync: &Sync,
    patient: Uuid,
    at: &str,
    chosen: &[Uuid],
    reason: &str,
) -> Result<Value, Failed> {
    let path = with_query(
        &format!("/{patient}/vitals/set/in-error"),
        &[("at", Some(at))],
    );
    let body = MarkInError { chosen, reason };
    post(sync, "mark the readings", &path, Some(&body)).await
}

async fn lists(sync: &Sync, patient: Uuid, sensitive: bool) -> Result<Value, Failed> {
    let path = with_query(
        &format!("/{patient}/lists"),
        &[("sensitive", flag(sensitive))],
    );
    get(sync, "load the lists", &path).await
}

fn entry_path(patient: Uuid, list: &str, entry: Option<Uuid>) -> Result<String, Failed> {
    let list = list_path(list)?;
    Ok(match entry {
        Some(entry) => format!("/{patient}/lists/{list}/entry/{entry}"),
        None => format!("/{patient}/lists/{list}/entry"),
    })
}

async fn entry(
    sync: &Sync,
    patient: Uuid,
    list: &str,
    entry: Option<Uuid>,
) -> Result<Value, Failed> {
    let path = entry_path(patient, list, entry)?;
    get(sync, "load the form", &path).await
}

async fn save_entry(
    sync: &Sync,
    patient: Uuid,
    list: &str,
    entry: Option<Uuid>,
    fields: &EntryFields,
) -> Result<Value, Failed> {
    let path = entry_path(patient, list, entry)?;
    post(sync, "save the entry", &path, Some(fields)).await
}

async fn no_known_allergies(sync: &Sync, patient: Uuid) -> Result<Value, Failed> {
    let path = format!("/{patient}/no-known-allergies");
    post(sync, "record no known allergies", &path, NO_BODY).await
}

async fn history(sync: &Sync, patient: Uuid, sensitive: bool) -> Result<Value, Failed> {
    let path = with_query(
        &format!("/{patient}/lists/history"),
        &[("sensitive", flag(sensitive))],
    );
    get(sync, "load the history", &path).await
}

async fn codes(sync: &Sync, kind: &str, typed: &str) -> Result<Value, Failed> {
    if !KINDS.contains(&kind) {
        return Err(refused("That isn't a kind of code the form searches."));
    }
    let path = with_query("/codes", &[("kind", Some(kind)), ("q", Some(typed))]);
    get(sync, "search the codes", &path).await
}

// The commands. Each checks the lock first and once the answer is in, and afterwards hands a sign-in the server ended
// to the lock, and an update the server asked for to the update check, as the administrator's commands do.

async fn answered<'a, T, F: Future<Output = Result<T, Failed>>>(
    app: &'a App,
    request: impl FnOnce(&'a Sync) -> F,
) -> Result<T, Failed> {
    app.unlocked().map_err(|words| Failed::Stopped { words })?;
    let sync = app.sync().map_err(|words| Failed::Problem { words })?;
    let answer = request(sync).await;
    app.unlocked().map_err(|words| Failed::Stopped { words })?;
    answer
}

macro_rules! asked {
    ($app:expr, $handle:expr, |$sync:ident| $request:expr) => {{
        let answer = answered(&$app, |$sync| $request).await;
        $app.after_request(&$handle);
        answer
    }};
}

#[tauri::command]
pub async fn chart_vitals(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    earlier: bool,
    show_errors: bool,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| vitals(
        sync,
        patient,
        earlier,
        show_errors
    ))
}

#[tauri::command]
pub async fn chart_record_vitals(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    values: BTreeMap<String, String>,
    taken_at: String,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| record_vitals(
        sync, patient, &values, &taken_at
    ))
}

#[tauri::command]
pub async fn chart_vital_set(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    at: String,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| vital_set(sync, patient, &at))
}

#[tauri::command]
pub async fn chart_mark_in_error(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    at: String,
    chosen: Vec<Uuid>,
    reason: String,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| mark_in_error(
        sync, patient, &at, &chosen, &reason
    ))
}

#[tauri::command]
pub async fn chart_lists(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    sensitive: bool,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| lists(sync, patient, sensitive))
}

#[tauri::command]
pub async fn chart_entry(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    list: String,
    entry: Option<Uuid>,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| self::entry(sync, patient, &list, entry))
}

#[tauri::command]
pub async fn chart_save_entry(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    list: String,
    entry: Option<Uuid>,
    fields: EntryFields,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| save_entry(
        sync, patient, &list, entry, &fields
    ))
}

#[tauri::command]
pub async fn chart_no_known_allergies(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| no_known_allergies(sync, patient))
}

#[tauri::command]
pub async fn chart_list_history(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    sensitive: bool,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| history(sync, patient, sensitive))
}

#[tauri::command]
pub async fn chart_codes(
    app: State<'_, App>,
    handle: AppHandle,
    kind: String,
    q: String,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| codes(sync, &kind, &q))
}

#[cfg(test)]
mod tests {
    use keyring_core::api::CredentialStoreApi;
    use keyring_core::mock;
    use serde_json::json;

    use super::*;
    use crate::test_support::{FakeServer, HANG_UP, REVOKED_STATUS, nothing_there};

    const ACCOUNT: &str = "018f0000-0000-7000-8000-0000000000a1";
    const PATIENT: &str = "018f0000-0000-7000-8000-0000000000d1";
    const ENTRY: &str = "018f0000-0000-7000-8000-0000000000e1";

    fn signed_in(servers: &[&str], roles: Option<&[&str]>) -> Sync {
        let credentials = mock::Store::new().unwrap();
        let entry = credentials
            .build(crate::key::SERVICE, "server-session", None)
            .unwrap();
        if let Some(roles) = roles {
            let session = json!({ "token": "the-token", "displayName": "Dr. Example",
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

    fn clinician_session(servers: &[&str]) -> Sync {
        signed_in(servers, Some(&["Clinician"]))
    }

    fn patient() -> Uuid {
        PATIENT.parse().unwrap()
    }

    fn the_api(request: &crate::test_support::Request) -> (u16, String) {
        (200, json!({ "answered": request.0 }).to_string())
    }

    /// Each command sends the method, path, query and body the API expects (DesktopChartEditingApi), with the
    /// session's token, and hands the page the API's answer.
    #[tokio::test]
    async fn each_request_is_the_one_the_api_expects() {
        let server = FakeServer::start(the_api);
        let sync = clinician_session(&[&server.url]);
        let patient = patient();
        let entry_id: Uuid = ENTRY.parse().unwrap();
        let values = BTreeMap::from([
            ("8480-6".to_owned(), "128".to_owned()),
            ("8462-4".to_owned(), "82".to_owned()),
        ]);
        let fields = EntryFields {
            name: Some("Peanut".to_owned()),
            status: Some("active".to_owned()),
            reaction: Some("Hives".to_owned()),
            criticality: Some("high".to_owned()),
            new_entry_id: Some(entry_id),
            ..EntryFields::default()
        };

        let answer = vitals(&sync, patient, false, false).await.unwrap();
        assert_eq!(
            answer["answered"],
            format!("GET {PATIENTS}/{patient}/vitals")
        );
        vitals(&sync, patient, true, true).await.unwrap();
        record_vitals(&sync, patient, &values, "2026-11-29T09:30")
            .await
            .unwrap();
        vital_set(&sync, patient, "2026-11-29T09:30:00")
            .await
            .unwrap();
        mark_in_error(
            &sync,
            patient,
            "2026-11-29T09:30:00",
            &[entry_id],
            "Synthetic: wrong cuff",
        )
        .await
        .unwrap();
        lists(&sync, patient, false).await.unwrap();
        lists(&sync, patient, true).await.unwrap();
        entry(&sync, patient, "allergies", None).await.unwrap();
        entry(&sync, patient, "diagnoses", Some(entry_id))
            .await
            .unwrap();
        save_entry(&sync, patient, "allergies", None, &fields)
            .await
            .unwrap();
        save_entry(
            &sync,
            patient,
            "medications",
            Some(entry_id),
            &EntryFields::default(),
        )
        .await
        .unwrap();
        no_known_allergies(&sync, patient).await.unwrap();
        history(&sync, patient, true).await.unwrap();
        codes(&sync, "condition", "e11.9 & more").await.unwrap();

        let base = format!("{PATIENTS}/{patient}");
        let none = || None;
        let expected = [
            (format!("GET {base}/vitals"), none()),
            (
                format!("GET {base}/vitals?earlier=true&showErrors=true"),
                none(),
            ),
            (
                format!("POST {base}/vitals"),
                Some(
                    json!({ "values": { "8462-4": "82", "8480-6": "128" }, "takenAt": "2026-11-29T09:30" }),
                ),
            ),
            (
                format!("GET {base}/vitals/set?at=2026-11-29T09%3A30%3A00"),
                none(),
            ),
            (
                format!("POST {base}/vitals/set/in-error?at=2026-11-29T09%3A30%3A00"),
                Some(json!({ "chosen": [ENTRY], "reason": "Synthetic: wrong cuff" })),
            ),
            (format!("GET {base}/lists"), none()),
            (format!("GET {base}/lists?sensitive=true"), none()),
            (format!("GET {base}/lists/allergies/entry"), none()),
            (format!("GET {base}/lists/diagnoses/entry/{ENTRY}"), none()),
            (
                format!("POST {base}/lists/allergies/entry"),
                Some(
                    json!({ "name": "Peanut", "status": "active", "reaction": "Hives", "severity": null,
                    "criticality": "high", "dosage": null, "started": null, "stopped": null, "onset": null,
                    "sensitive": false, "newEntryId": ENTRY }),
                ),
            ),
            (
                format!("POST {base}/lists/medications/entry/{ENTRY}"),
                Some(
                    json!({ "name": null, "status": null, "reaction": null, "severity": null,
                    "criticality": null, "dosage": null, "started": null, "stopped": null, "onset": null,
                    "sensitive": false }),
                ),
            ),
            (format!("POST {base}/no-known-allergies"), none()),
            (format!("GET {base}/lists/history?sensitive=true"), none()),
            (
                format!("GET {PATIENTS}/codes?kind=condition&q=e11.9+%26+more"),
                none(),
            ),
        ];
        let requests = server.requests();
        assert_eq!(requests.len(), expected.len());
        for (request, (path, body)) in requests.iter().zip(expected) {
            assert_eq!(request.0, path);
            assert_eq!(request.1.as_deref(), Some("Bearer the-token"), "{path}");
            let sent: Option<Value> =
                (!request.2.is_empty()).then(|| serde_json::from_str(&request.2).unwrap());
            assert_eq!(sent, body, "{path}");
        }
    }

    /// A list or a code kind the API doesn't have, and a session that isn't a clinician's, are refused here: nothing
    /// reaches the network. Signed out, the sign-in takes over.
    #[tokio::test]
    async fn what_the_api_would_refuse_is_never_sent() {
        let server = FakeServer::start(the_api);
        let sync = clinician_session(&[&server.url]);
        assert!(matches!(
            entry(&sync, patient(), "../admin", None).await,
            Err(Failed::Refused { .. })
        ));
        assert!(matches!(
            save_entry(&sync, patient(), "notes", None, &EntryFields::default()).await,
            Err(Failed::Refused { .. })
        ));
        assert!(matches!(
            codes(&sync, "order-lab", "cbc").await,
            Err(Failed::Refused { .. })
        ));
        for roles in [&["Admin"][..], &[]] {
            let other = signed_in(&[&server.url], Some(roles));
            assert_eq!(
                vitals(&other, patient(), false, false).await.unwrap_err(),
                refused(NOT_CLINICIAN)
            );
            assert_eq!(
                no_known_allergies(&other, patient()).await.unwrap_err(),
                refused(NOT_CLINICIAN)
            );
        }
        let signed_out = signed_in(&[&server.url], None);
        assert!(matches!(
            lists(&signed_out, patient(), false).await,
            Err(Failed::Stopped { .. })
        ));
        assert!(server.requests().is_empty());
    }

    /// Each way a request doesn't happen reaches the page as its kind: no server, a write not confirmed, the server's
    /// refusal with its words and fields (the chart's, read-only, a form's), anything else, and a revoked sign-in.
    #[tokio::test]
    async fn each_failure_reaches_the_page_as_its_kind() {
        let address = nothing_there();
        let Failed::Unreachable { words } =
            vitals(&clinician_session(&[&address]), patient(), false, false)
                .await
                .unwrap_err()
        else {
            panic!("reached");
        };
        assert!(
            words.starts_with(&format!("Couldn't connect to {address} (")),
            "{words}"
        );

        let not_saved = FakeServer::start(|_| {
            (
                503,
                json!({ "problem": "Not saved. The clinic's server can't be reached." })
                    .to_string(),
            )
        });
        assert_eq!(
            no_known_allergies(&clinician_session(&[&not_saved.url]), patient())
                .await
                .unwrap_err(),
            Failed::Unknown {
                words: "Not saved. The clinic's server can't be reached.".to_owned()
            }
        );

        let refuses = FakeServer::start(|request| {
            if request.0.ends_with("/vitals") && request.0.starts_with("POST") {
                (400, json!({ "title": "One or more validation errors occurred.", "status": 400,
                    "errors": { "8462-4": ["Both blood pressure numbers are required."], "takenAt": ["Taken is required."] } })
                    .to_string())
            } else if request.0.contains("/no-known-allergies") {
                (403, json!({ "problem": "You can't change this patient's allergies now.", "code": "read-only" }).to_string())
            } else if request.0.contains("/lists/allergies/entry") {
                (
                    409,
                    json!({ "problem": "The entry changed, or this isn't one of your patients." })
                        .to_string(),
                )
            } else if request.0.contains("/lists") {
                (
                    403,
                    json!({ "problem": "Not one of your patients.", "code": "not-on-panel" })
                        .to_string(),
                )
            } else {
                (429, "{}".to_owned())
            }
        });
        let sync = clinician_session(&[&refuses.url]);
        assert_eq!(
            record_vitals(&sync, patient(), &BTreeMap::new(), "")
                .await
                .unwrap_err(),
            Failed::Refused {
                words: "Both blood pressure numbers are required. Taken is required.".to_owned(),
                fields: BTreeMap::from([
                    (
                        "8462-4".to_owned(),
                        vec!["Both blood pressure numbers are required.".to_owned()]
                    ),
                    ("takenAt".to_owned(), vec!["Taken is required.".to_owned()]),
                ]),
            }
        );
        assert_eq!(
            no_known_allergies(&sync, patient()).await.unwrap_err(),
            refused("You can't change this patient's allergies now.")
        );
        assert_eq!(
            save_entry(&sync, patient(), "allergies", None, &EntryFields::default())
                .await
                .unwrap_err(),
            refused("The entry changed, or this isn't one of your patients.")
        );
        assert_eq!(
            lists(&sync, patient(), false).await.unwrap_err(),
            refused("Not one of your patients.")
        );
        assert_eq!(
            vital_set(&sync, patient(), "2026-11-29T09:30:00")
                .await
                .unwrap_err(),
            Failed::Problem {
                words: "Couldn't load the set. The server answered 429 Too Many Requests."
                    .to_owned()
            }
        );

        let revoked = FakeServer::start(|_| (REVOKED_STATUS, "{}".to_owned()));
        let sync = clinician_session(&[&revoked.url]);
        assert!(matches!(
            history(&sync, patient(), false).await.unwrap_err(),
            Failed::Stopped { .. }
        ));
        assert_eq!(
            sync.take_ending(),
            Some(crate::sync::Ending::Revoked),
            "handed on"
        );
    }

    /// A write that isn't confirmed is sent once: not again to the same server nor to the next.
    #[tokio::test]
    async fn a_write_that_isnt_confirmed_is_not_sent_again() {
        let next = FakeServer::start(the_api);
        for status in [503, HANG_UP] {
            let first = FakeServer::start(move |_| (status, "{}".to_owned()));
            let sync = clinician_session(&[&first.url, &next.url]);
            let values = BTreeMap::from([("8867-4".to_owned(), "70".to_owned())]);
            for write in [
                record_vitals(&sync, patient(), &values, "2026-11-29T09:30").await,
                mark_in_error(
                    &sync,
                    patient(),
                    "2026-11-29T09:30:00",
                    &[patient()],
                    "Synthetic.",
                )
                .await,
                save_entry(&sync, patient(), "diagnoses", None, &EntryFields::default()).await,
                no_known_allergies(&sync, patient()).await,
            ] {
                assert!(matches!(write, Err(Failed::Unknown { .. })), "{status}");
            }
            assert_eq!(first.requests().len(), 4, "{status}: each once");
        }
        assert!(next.requests().is_empty(), "never to the next server");
        // A read passes over a server that answers 503 to the next.
        let busy = FakeServer::start(|_| (503, "{}".to_owned()));
        let sync = clinician_session(&[&busy.url, &next.url]);
        lists(&sync, patient(), false).await.unwrap();
        assert_eq!(next.requests().len(), 1);
    }

    /// An answer that arrives after the window locked, or after the clinician signed out, gives the page nothing, for a
    /// read and for a write alike. Answered while nothing changed, it does.
    #[tokio::test]
    async fn an_answer_after_the_lock_or_a_sign_out_gives_the_page_nothing() {
        use std::sync::Mutex;

        use ehr_desktop::lock::{Lock, Moment};
        use tokio::sync::Notify;

        for write in [false, true] {
            for meanwhile in ["nothing", "the lock", "a sign-out"] {
                let (heard, mut hearing) = tokio::sync::mpsc::unbounded_channel();
                let (go, going) = std::sync::mpsc::channel::<()>();
                let going = Mutex::new(going);
                let server = FakeServer::start(move |request| {
                    heard.send(()).unwrap();
                    going.lock().unwrap().recv().unwrap();
                    the_api(request)
                });
                let mut lock = Lock::new(
                    crate::times(),
                    Some(std::time::SystemTime::now()),
                    false,
                    Moment::now(),
                );
                lock.unlocked(Moment::now());
                let store =
                    crate::store::Store::open(std::path::Path::new(":memory:"), &[7; 32]).unwrap();
                let app = App {
                    store: Ok(Mutex::new(store)),
                    sync: Ok(clinician_session(&[&server.url])),
                    status: Mutex::new(crate::Status::default()),
                    wake: Notify::new(),
                    lock: Mutex::new(lock),
                    notice: Mutex::new(None),
                    database: None,
                    deleted: Mutex::new(None),
                    version: "0.2.0".to_owned(),
                    updates: crate::updates::Updates::default(),
                };
                let meanwhile_happens = async {
                    hearing.recv().await.unwrap();
                    match meanwhile {
                        "the lock" => app.lock().lock_now(Moment::now()),
                        "a sign-out" => app.sync().unwrap().forget_kept().unwrap(),
                        _ => {}
                    }
                    go.send(()).unwrap();
                };

                let answer = if write {
                    let (done, ()) = tokio::join!(
                        answered(&app, |sync| no_known_allergies(sync, patient())),
                        meanwhile_happens
                    );
                    done
                } else {
                    let (read, ()) = tokio::join!(
                        answered(&app, |sync| vitals(sync, patient(), false, false)),
                        meanwhile_happens
                    );
                    read
                };

                assert_eq!(server.requests().len(), 1, "{write} {meanwhile}: asked");
                match meanwhile {
                    "nothing" => assert!(answer.is_ok(), "{write}: {answer:?}"),
                    "the lock" => assert_eq!(
                        answer,
                        Err(Failed::Stopped {
                            words: "Locked.".to_owned()
                        }),
                        "{write}"
                    ),
                    _ => assert_eq!(
                        answer,
                        Err(Failed::Stopped {
                            words: SIGNED_OUT.to_owned()
                        }),
                        "{write}"
                    ),
                }
            }
        }
    }
}
