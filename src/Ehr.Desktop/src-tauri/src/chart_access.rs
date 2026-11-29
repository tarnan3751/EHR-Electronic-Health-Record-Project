//! The chart's "Patient portal" screens (frontend/js/chart-access/): a patient's pre-visit forms and one form's answers,
//! the people who can see the record, and the portal enrollment code. One command per request of the server's chart
//! access routes (src/Ehr.Web/Api/Desktop/DesktopChartAccessApi.cs, its JSON in DesktopChartAccessContract.cs, camelCase
//! on the wire), each asked for by the person on a screen, never by the background round (sync.rs). The server decides
//! who may read and change what, behind the chart's gate, and records it; each command checks the lock and that the
//! session is a clinician's before it asks, and again once the answer is in, only so that the page gets a clean answer.
//!
//! Nothing of these screens is stored on this computer: not the forms, their answers, the proxies nor a code. Each
//! screen asks the server whenever it's shown, so there is no offline version of them: with no server, a screen says
//! it needs one. A write is sent at most once (Sync::post); one not confirmed is never sent again from here, and the
//! screen reloads so the person sees whether it was applied.

use std::future::Future;

use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, State};
use uuid::Uuid;

use crate::App;
use crate::admin::Failed;
use crate::sync::Sync;
use crate::sync::request::NO_BODY;

/// Where the patients API is, under the desktop API.
const PATIENTS: &str = "/api/desktop/patients";

/// What a command answers for a session that isn't a clinician's, without asking the server.
const NOT_CLINICIAN: &str = "Only a clinician can do this.";

/// What an answer gives the page when the person who asked signed out, or the sign-in changed, while it was on its way.
const SIGNED_OUT: &str = "Signed out.";

// The JSON, as DesktopChartAccessContract.cs defines it. Times are the server's, in UTC, as strings: the page writes
// them on the clinic's clock (`clinicTimeZone`).

/// The pre-visit forms page: how many forms are hidden, or every form when sensitive items were asked to be shown.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct PatientForms {
    pub on_panel: bool,
    pub sensitive_shown: bool,
    pub hidden: i64,
    /// "yes", "not-on-panel", "needs-server" or "no-appointments".
    pub ask: String,
    pub upcoming: Vec<Upcoming>,
    pub questionnaires: Vec<Questionnaire>,
    pub forms: Vec<Form>,
    pub trends: Vec<ScoreTrend>,
    pub clinic_time_zone: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Upcoming {
    pub id: Uuid,
    pub starts_at: String,
    pub clinician: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct Questionnaire {
    pub code: String,
    pub title: String,
}

/// One form. `state`: "answered", "closed" or "open".
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Form {
    pub id: Uuid,
    pub appointment_id: Uuid,
    pub appointment_starts_at: String,
    pub appointment_clinician: String,
    pub appointment_status: String,
    pub questionnaire_code: String,
    pub title: String,
    pub state: String,
    pub opens_at: String,
    pub closes_at: String,
    pub visit_under_way: bool,
    pub requested_by: String,
    pub requested_at: String,
    pub response: Option<FormResponse>,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct FormResponse {
    pub id: Uuid,
    pub score: Option<i64>,
    pub max: Option<i64>,
    pub band: Option<String>,
    pub follow_up: bool,
    pub needs_review: Vec<i64>,
    pub answered_at: String,
    pub answered_by: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ScoreTrend {
    pub code: String,
    pub title: String,
    pub follow_up_at: Option<i64>,
    pub points: Vec<ScorePoint>,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct ScorePoint {
    pub at: String,
    pub score: f64,
    pub flag: Option<String>,
}

/// "Ask for form", as the forms page's form sends it.
#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct AskForForm<'a> {
    appointment_id: Option<Uuid>,
    questionnaire: &'a str,
}

/// One form's answers, as the Response page shows them.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct FormAnswers {
    pub id: Uuid,
    pub title: String,
    pub appointment_starts_at: String,
    pub appointment_clinician: String,
    pub answered_at: String,
    pub answered_by: String,
    pub score: Option<i64>,
    pub max: Option<i64>,
    pub band: Option<String>,
    pub follow_up: bool,
    pub needs_review: Vec<ReviewedQuestion>,
    pub prompt: String,
    pub answers: Vec<Answer>,
    pub attribution: Option<String>,
    pub clinic_time_zone: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct ReviewedQuestion {
    pub number: i64,
    pub text: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct Answer {
    pub question: String,
    pub answer: String,
    pub score: Option<i64>,
}

/// "People who can see this record". `change`: "yes", "not-on-panel" or "needs-server".
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Proxies {
    pub on_panel: bool,
    pub change: String,
    pub grants: Vec<Grant>,
    pub scopes: Vec<Choice>,
    pub durations: Vec<Duration>,
    pub clinic_time_zone: String,
}

/// A grant. `status`: "in-force", "removed" or "expired".
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Grant {
    pub id: Uuid,
    pub email: String,
    pub scope: String,
    pub scope_label: String,
    pub include_sensitive: bool,
    pub by_clinic: bool,
    pub granted_at: String,
    pub expires_at: String,
    pub revoked_at: Option<String>,
    pub status: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct Choice {
    pub value: String,
    pub label: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct Duration {
    pub days: i64,
    pub label: String,
}

/// "Give access", as the proxies page's form sends it.
#[derive(Serialize, Debug)]
struct GiveAccess<'a> {
    email: &'a str,
    scope: &'a str,
    days: Option<i64>,
}

/// What the page says once a change is done.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct Done {
    pub message: String,
}

/// A portal enrollment code: shown once, and never kept here.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct EnrollmentCode {
    pub code: String,
    pub valid_days: i64,
}

// The requests, on the sync client: each refused without a request for a session that isn't a clinician's.

/// Only a clinician's session is sent: signed out, the sign-in takes over; anyone else is refused here.
fn clinician(sync: &Sync, doing: &str) -> Result<(), Failed> {
    if sync.account().is_none() {
        return Err(Failed::Stopped {
            words: format!("Sign in to {doing}."),
        });
    }
    if !sync.is_clinician() {
        return Err(Failed::Refused {
            words: NOT_CLINICIAN.to_owned(),
            fields: Default::default(),
        });
    }
    Ok(())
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

async fn get<T: DeserializeOwned>(sync: &Sync, doing: &str, path: &str) -> Result<T, Failed> {
    clinician(sync, doing)?;
    let answered = sync.get(doing, &format!("{PATIENTS}{path}")).await?;
    for_the_same_session(sync, answered.token, answered.value)
}

/// A write: sent at most once (Sync::post), and never again from here.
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

async fn forms(sync: &Sync, patient: Uuid, sensitive: bool) -> Result<PatientForms, Failed> {
    let path = if sensitive {
        format!("/{patient}/forms?sensitive=true")
    } else {
        format!("/{patient}/forms")
    };
    get(sync, "load the pre-visit forms", &path).await
}

async fn ask_form(
    sync: &Sync,
    patient: Uuid,
    appointment_id: Option<Uuid>,
    questionnaire: &str,
) -> Result<Done, Failed> {
    let ask = AskForForm {
        appointment_id,
        questionnaire,
    };
    let path = format!("/{patient}/forms");
    post(sync, "ask for the form", &path, Some(&ask)).await
}

async fn form_answers(sync: &Sync, patient: Uuid, response: Uuid) -> Result<FormAnswers, Failed> {
    let path = format!("/{patient}/forms/{response}");
    get(sync, "load the form", &path).await
}

async fn proxies(sync: &Sync, patient: Uuid) -> Result<Proxies, Failed> {
    let path = format!("/{patient}/proxies");
    get(sync, "load who can see this record", &path).await
}

async fn give_access(
    sync: &Sync,
    patient: Uuid,
    email: &str,
    scope: &str,
    days: Option<i64>,
) -> Result<Done, Failed> {
    let give = GiveAccess { email, scope, days };
    let path = format!("/{patient}/proxies");
    post(sync, "give access", &path, Some(&give)).await
}

async fn remove_access(sync: &Sync, patient: Uuid, grant: Uuid) -> Result<Done, Failed> {
    let path = format!("/{patient}/proxies/{grant}/revoke");
    post(sync, "remove access", &path, NO_BODY).await
}

async fn enrollment_code(sync: &Sync, patient: Uuid) -> Result<EnrollmentCode, Failed> {
    let path = format!("/{patient}/enrollment-code");
    post(sync, "issue an enrollment code", &path, NO_BODY).await
}

// The commands. Each checks the lock first, as every command does, and afterwards hands a sign-in the server ended
// to the lock, and an update the server asked for to the update check, as the administrator's do.

/// Makes `request` while the window is unlocked, and gives its answer only if the window is still unlocked when it
/// arrives: under the lock nothing reaches the page (the session check is the request's, for_the_same_session).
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
pub async fn chart_forms(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    sensitive: bool,
) -> Result<PatientForms, Failed> {
    asked!(app, handle, |sync| forms(sync, patient, sensitive))
}

#[tauri::command]
pub async fn chart_ask_form(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    appointment_id: Option<Uuid>,
    questionnaire: String,
) -> Result<Done, Failed> {
    asked!(app, handle, |sync| ask_form(
        sync,
        patient,
        appointment_id,
        &questionnaire
    ))
}

#[tauri::command]
pub async fn chart_form_answers(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    response: Uuid,
) -> Result<FormAnswers, Failed> {
    asked!(app, handle, |sync| form_answers(sync, patient, response))
}

#[tauri::command]
pub async fn chart_proxies(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
) -> Result<Proxies, Failed> {
    asked!(app, handle, |sync| proxies(sync, patient))
}

#[tauri::command]
pub async fn chart_give_access(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    email: String,
    scope: String,
    days: Option<i64>,
) -> Result<Done, Failed> {
    asked!(app, handle, |sync| give_access(
        sync, patient, &email, &scope, days
    ))
}

#[tauri::command]
pub async fn chart_remove_access(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    grant: Uuid,
) -> Result<Done, Failed> {
    asked!(app, handle, |sync| remove_access(sync, patient, grant))
}

#[tauri::command]
pub async fn chart_enrollment_code(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
) -> Result<EnrollmentCode, Failed> {
    asked!(app, handle, |sync| enrollment_code(sync, patient))
}

#[cfg(test)]
mod tests {
    use std::collections::BTreeMap;

    use keyring_core::api::CredentialStoreApi;
    use keyring_core::mock;
    use serde_json::{Value, json};

    use super::*;
    use crate::test_support::{FakeServer, HANG_UP, REVOKED_STATUS, nothing_there};

    const ACCOUNT: &str = "018f0000-0000-7000-8000-0000000000a1";
    const PATIENT: &str = "018f0000-0000-7000-8000-0000000000c1";
    const OTHER: &str = "018f0000-0000-7000-8000-0000000000d1";

    /// A sync client for `servers`, signed in with `roles`, or signed out.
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

    fn other() -> Uuid {
        OTHER.parse().unwrap()
    }

    fn forms_answer() -> Value {
        json!({ "onPanel": true, "sensitiveShown": true, "hidden": 0, "ask": "yes",
            "upcoming": [{ "id": OTHER, "startsAt": "2026-12-01T16:00:00+00:00", "clinician": "Dr. Example" }],
            "questionnaires": [{ "code": "44249-1", "title": "Patient Health Questionnaire-9 (PHQ-9)" }],
            "forms": [{ "id": OTHER, "appointmentId": OTHER, "appointmentStartsAt": "2026-12-01T16:00:00+00:00",
                "appointmentClinician": "Dr. Example", "appointmentStatus": "Booked", "questionnaireCode": "44249-1",
                "title": "Patient Health Questionnaire-9 (PHQ-9)", "state": "answered",
                "opensAt": "2026-11-24T16:00:00+00:00", "closesAt": "2026-12-01T16:30:00+00:00", "visitUnderWay": false,
                "requestedBy": "Dr. Example", "requestedAt": "2026-11-28T10:00:00+00:00",
                "response": { "id": OTHER, "score": 21, "max": 27, "band": "Severe", "followUp": true, "needsReview": [9],
                    "answeredAt": "2026-11-29T10:00:00+00:00", "answeredBy": "the patient" } }],
            "trends": [{ "code": "44249-1", "title": "Patient Health Questionnaire-9 (PHQ-9): total score",
                "followUpAt": 10, "points": [{ "at": "2026-11-29T10:00:00+00:00", "score": 21.0, "flag": "Needs follow-up" }] }],
            "clinicTimeZone": "UTC", "copy": { "site": "on_prem", "watermark": "1" } })
    }

    /// The API's answer to each request, as DesktopChartAccessApi gives it.
    fn the_api(request: &crate::test_support::Request) -> (u16, String) {
        let (method_and_path, _, _) = request;
        let get = method_and_path.starts_with("GET");
        let path = method_and_path.split_once(' ').unwrap().1;
        let answer = match path {
            path if get && path.contains("/forms/") => json!({ "id": OTHER,
                "title": "Patient Health Questionnaire-9 (PHQ-9)", "appointmentStartsAt": "2026-12-01T16:00:00+00:00",
                "appointmentClinician": "Dr. Example", "answeredAt": "2026-11-29T10:00:00+00:00",
                "answeredBy": "Sam (proxy), not the patient", "score": 14, "max": 27, "band": "Moderate", "followUp": true,
                "needsReview": [{ "number": 9, "text": "Thoughts that you would be better off dead" }],
                "prompt": "Over the last 2 weeks…", "answers": [{ "question": "Little interest", "answer": "Not at all", "score": 0 },
                    { "question": "How difficult", "answer": "Not answered" }],
                "attribution": null, "clinicTimeZone": "UTC", "copy": { "site": "on_prem", "watermark": "1" } }),
            path if get && path.contains("/forms") => forms_answer(),
            path if get && path.ends_with("/proxies") => json!({ "onPanel": true, "change": "yes",
                "grants": [{ "id": OTHER, "email": "proxy@example.com", "scope": "record",
                    "scopeLabel": "Record, results and appointments", "includeSensitive": false, "byClinic": true,
                    "grantedAt": "2026-11-28T10:00:00+00:00", "expiresAt": "2027-02-26T09:00:00+00:00", "status": "in-force" }],
                "scopes": [{ "value": "record", "label": "Record, results and appointments" }],
                "durations": [{ "days": 30, "label": "30 days" }, { "days": 90, "label": "90 days" }],
                "clinicTimeZone": "UTC", "copy": { "site": "on_prem", "watermark": "1" } }),
            path if path.ends_with("/enrollment-code") => {
                json!({ "code": "ABCD-EFGH-JKLM", "validDays": 14 })
            }
            path if path.ends_with("/revoke") => json!({ "message": "Access removed." }),
            path if path.ends_with("/proxies") => json!({ "message": "Access given." }),
            _ => json!({ "message": "Form asked for." }),
        };
        (200, answer.to_string())
    }

    /// Each request goes with the method, path, query and body the API expects (DesktopChartAccessApi), with the
    /// session's token, and the API's answer is read.
    #[tokio::test]
    async fn each_request_is_the_one_the_api_expects() {
        let server = FakeServer::start(the_api);
        let sync = clinician_session(&[&server.url]);

        let listed = forms(&sync, patient(), false).await.unwrap();
        assert_eq!(listed.ask, "yes");
        assert_eq!(listed.forms[0].response.as_ref().unwrap().needs_review, [9]);
        assert_eq!(
            listed.trends[0].points[0].flag.as_deref(),
            Some("Needs follow-up")
        );
        forms(&sync, patient(), true).await.unwrap();
        assert_eq!(
            ask_form(&sync, patient(), Some(other()), "44249-1")
                .await
                .unwrap()
                .message,
            "Form asked for."
        );
        ask_form(&sync, patient(), None, "").await.unwrap();
        let answers = form_answers(&sync, patient(), other()).await.unwrap();
        assert_eq!(answers.needs_review[0].number, 9);
        assert_eq!(answers.answers[1].score, None);
        let people = proxies(&sync, patient()).await.unwrap();
        assert_eq!(people.grants[0].status, "in-force");
        assert_eq!(people.durations[1].days, 90);
        assert_eq!(
            give_access(&sync, patient(), "proxy@example.com", "record", Some(90))
                .await
                .unwrap()
                .message,
            "Access given."
        );
        assert_eq!(
            remove_access(&sync, patient(), other())
                .await
                .unwrap()
                .message,
            "Access removed."
        );
        let code = enrollment_code(&sync, patient()).await.unwrap();
        assert_eq!(
            (code.code.as_str(), code.valid_days),
            ("ABCD-EFGH-JKLM", 14)
        );

        let base = format!("/api/desktop/patients/{PATIENT}");
        let none = || None;
        let expected = [
            (format!("GET {base}/forms"), none()),
            (format!("GET {base}/forms?sensitive=true"), none()),
            (
                format!("POST {base}/forms"),
                Some(json!({ "appointmentId": OTHER, "questionnaire": "44249-1" })),
            ),
            (
                format!("POST {base}/forms"),
                Some(json!({ "appointmentId": null, "questionnaire": "" })),
            ),
            (format!("GET {base}/forms/{OTHER}"), none()),
            (format!("GET {base}/proxies"), none()),
            (
                format!("POST {base}/proxies"),
                Some(json!({ "email": "proxy@example.com", "scope": "record", "days": 90 })),
            ),
            (format!("POST {base}/proxies/{OTHER}/revoke"), none()),
            (format!("POST {base}/enrollment-code"), none()),
        ];
        let requests = server.requests();
        assert_eq!(requests.len(), expected.len());
        for ((method_and_path, authorization, body), (want, want_body)) in
            requests.iter().zip(expected)
        {
            assert_eq!(method_and_path, &want);
            assert_eq!(authorization.as_deref(), Some("Bearer the-token"), "{want}");
            match want_body {
                Some(want_body) => {
                    assert_eq!(
                        serde_json::from_str::<Value>(body).unwrap(),
                        want_body,
                        "{want}"
                    )
                }
                None => assert!(body.is_empty(), "{want}: {body}"),
            }
        }
    }

    /// A session that isn't a clinician's is refused here, an administrator's included, and signed out the sign-in
    /// takes over: nothing reaches the network. An account with both roles is a clinician's.
    #[tokio::test]
    async fn only_a_clinicians_session_is_sent() {
        let server = FakeServer::start(the_api);
        let admin = signed_in(&[&server.url], Some(&["Admin"]));
        let out = signed_in(&[&server.url], None);
        let refused = Failed::Refused {
            words: NOT_CLINICIAN.to_owned(),
            fields: BTreeMap::new(),
        };

        assert_eq!(forms(&admin, patient(), false).await.unwrap_err(), refused);
        assert_eq!(
            enrollment_code(&admin, patient()).await.unwrap_err(),
            refused
        );
        assert_eq!(
            remove_access(&admin, patient(), other()).await.unwrap_err(),
            refused
        );
        assert_eq!(
            proxies(&out, patient()).await.unwrap_err(),
            Failed::Stopped {
                words: "Sign in to load who can see this record.".to_owned()
            }
        );
        assert!(server.requests().is_empty(), "nothing sent");

        let both = signed_in(&[&server.url], Some(&["Admin", "Clinician"]));
        assert_eq!(proxies(&both, patient()).await.unwrap().grants.len(), 1);
    }

    /// Each failure kind reaches the page as its own kind: no server, an unconfirmed write, the chart's refusal and a
    /// form's field messages by field, the sign-in's end, and anything else.
    #[tokio::test]
    async fn each_failure_reaches_the_page_as_its_kind() {
        let address = nothing_there();
        let Failed::Unreachable { words } =
            forms(&clinician_session(&[&address]), patient(), false)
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
            enrollment_code(&clinician_session(&[&not_saved.url]), patient())
                .await
                .unwrap_err(),
            Failed::Unknown {
                words: "Not saved. The clinic's server can't be reached.".to_owned()
            }
        );

        let refuses = FakeServer::start(|request| {
            if request.0.ends_with("/proxies") && request.0.starts_with("POST") {
                (
                    400,
                    json!({ "title": "One or more validation errors occurred.", "status": 400,
                        "errors": { "email": ["Enter the person's email address."], "days": ["Choose how long the access lasts."] } })
                    .to_string(),
                )
            } else if request.0.ends_with("/forms") && request.0.starts_with("POST") {
                (
                    409,
                    json!({ "problem": "That questionnaire is already asked for at that appointment." }).to_string(),
                )
            } else if request.0.contains("/forms/") {
                (404, String::new())
            } else if request.0.ends_with("/proxies") {
                (
                    403,
                    json!({ "problem": "Not one of your patients. Break the glass to open their chart.", "code": "not-on-panel" })
                        .to_string(),
                )
            } else {
                (429, "{}".to_owned())
            }
        });
        let sync = clinician_session(&[&refuses.url]);
        assert_eq!(
            give_access(&sync, patient(), "", "record", Some(7))
                .await
                .unwrap_err(),
            Failed::Refused {
                words: "Choose how long the access lasts. Enter the person's email address."
                    .to_owned(),
                fields: BTreeMap::from([
                    (
                        "days".to_owned(),
                        vec!["Choose how long the access lasts.".to_owned()]
                    ),
                    (
                        "email".to_owned(),
                        vec!["Enter the person's email address.".to_owned()]
                    ),
                ]),
            }
        );
        assert_eq!(
            ask_form(&sync, patient(), Some(other()), "44249-1")
                .await
                .unwrap_err(),
            Failed::Refused {
                words: "That questionnaire is already asked for at that appointment.".to_owned(),
                fields: BTreeMap::new(),
            }
        );
        assert!(matches!(
            form_answers(&sync, patient(), other()).await.unwrap_err(),
            Failed::Refused { .. }
        ));
        assert_eq!(
            proxies(&sync, patient()).await.unwrap_err(),
            Failed::Refused {
                words: "Not one of your patients. Break the glass to open their chart.".to_owned(),
                fields: BTreeMap::new(),
            }
        );
        assert_eq!(
            enrollment_code(&sync, patient()).await.unwrap_err(),
            Failed::Problem {
                words:
                    "Couldn't issue an enrollment code. The server answered 429 Too Many Requests."
                        .to_owned()
            }
        );

        let revoked = FakeServer::start(|_| (REVOKED_STATUS, "{}".to_owned()));
        let sync = clinician_session(&[&revoked.url]);
        assert!(matches!(
            forms(&sync, patient(), true).await.unwrap_err(),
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

            for write in [
                ask_form(&sync, patient(), Some(other()), "44249-1")
                    .await
                    .map(|_| ()),
                give_access(&sync, patient(), "proxy@example.com", "record", Some(90))
                    .await
                    .map(|_| ()),
                remove_access(&sync, patient(), other()).await.map(|_| ()),
                enrollment_code(&sync, patient()).await.map(|_| ()),
            ] {
                assert!(matches!(write, Err(Failed::Unknown { .. })), "{status}");
            }
            assert_eq!(first.requests().len(), 4, "{status}: each once");
        }
        assert!(next.requests().is_empty(), "never to the next server");
    }

    /// An answer that arrives after the window locked, or after the clinician signed out, gives the page nothing, for
    /// a read and for a write alike. Answered while nothing changed, it does.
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
                    let (code, ()) = tokio::join!(
                        answered(&app, |sync| enrollment_code(sync, patient())),
                        meanwhile_happens
                    );
                    code.map(|code| code.code)
                } else {
                    let (people, ()) = tokio::join!(
                        answered(&app, |sync| proxies(sync, patient())),
                        meanwhile_happens
                    );
                    people.map(|people| people.grants[0].email.clone())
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
