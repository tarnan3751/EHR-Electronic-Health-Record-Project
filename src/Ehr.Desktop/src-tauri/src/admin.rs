//! The administrator's screens' requests (frontend/js/admin/): one command per request of the server's administration
//! API (src/Ehr.Web/Api/Desktop/DesktopAdminApi.cs, its JSON in DesktopAdminContract.cs, camelCase on the wire), each
//! asked for by the person on a screen, never by the background round (sync.rs). The server decides what an
//! administrator may do, and records it; each command checks the lock and that the session is an administrator's
//! before it asks, only so that the page gets a clean answer without a request.
//!
//! Nothing administrative is stored on this computer: not the staff, the audit log, an emergency access or its review,
//! nor the inbox. Each screen asks the server whenever it's shown, so there is no offline version of these screens:
//! with no server, a screen says it needs one.

use std::collections::BTreeMap;
use std::future::Future;

use reqwest::Url;
use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, State};
use uuid::Uuid;

use crate::App;
use crate::sync::Sync;
use crate::sync::request::{Failure, NO_BODY};

/// Where the administration API is, under the desktop API.
const ADMIN: &str = "/api/desktop/admin";

/// What a command answers for a session that isn't an administrator's, without asking the server.
const NOT_ADMIN: &str = "Only an administrator can do this.";

/// What an answer gives the page when the person who asked signed out, or the sign-in changed, while it was on its way.
const SIGNED_OUT: &str = "Signed out.";

/// How a request didn't happen, for the page (frontend/js/admin/common.js), by `kind`.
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

// The JSON, as DesktopAdminContract.cs defines it. Times are the server's, in UTC, as strings: the page shows them.

/// A staff account as the staff page lists it, with the page's words for its status.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct StaffMember {
    pub id: Uuid,
    pub display_name: String,
    pub email: String,
    pub roles: Vec<String>,
    pub status: String,
    pub disabled: bool,
    pub locked_until: Option<String>,
    pub set_up: bool,
    pub authenticator: bool,
    pub own: bool,
}

/// A new staff account, as the staff page's form asks for it.
#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct NewStaffMember<'a> {
    email: &'a str,
    display_name: &'a str,
    clinician: bool,
    admin: bool,
}

/// The one-time setup link of an account just created or given a new one: shown once, and never kept here.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct SetupLink {
    pub id: Uuid,
    pub link: String,
}

/// What the staff page says once an action on an account is done.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct AdminDone {
    pub message: String,
}

/// An account's desktop sign-ins as their page shows them.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopSignInsSummary {
    pub id: Uuid,
    pub display_name: String,
    pub unended: i64,
    pub what_is_lost: String,
    pub revoke_now: String,
    pub not_now: Option<String>,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct DesktopSignInsRevoked {
    pub revoked: i64,
    pub message: String,
}

/// The audit page's filters, as the page's form gives them: empty ones are left out of the query.
#[derive(Deserialize, Debug, Default)]
#[serde(rename_all = "camelCase", default)]
pub struct AuditQuery {
    action: Option<String>,
    part: Option<String>,
    actor: Option<String>,
    patient: Option<String>,
    from: Option<String>,
    to: Option<String>,
    flagged: bool,
    review: Option<String>,
    before: Option<String>,
}

/// A page of the audit log, newest first, and the choices of its filters.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct AuditLogPage {
    pub events: Vec<AuditRow>,
    pub more: bool,
    pub older_before: Option<String>,
    pub actions: Vec<AuditChoice>,
    pub parts: Vec<String>,
    pub staff: Vec<AuditChoice>,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct AuditChoice {
    pub value: String,
    pub name: String,
}

/// One event as the audit page's row shows it: the patient by ID, never a value of patient data.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct AuditRow {
    pub id: Uuid,
    pub occurred_at: String,
    pub actor_id: Option<Uuid>,
    pub actor: String,
    pub action: String,
    pub action_name: String,
    pub patient_id: Option<Uuid>,
    pub table: Option<String>,
    pub row_id: Option<Uuid>,
    pub part: Option<String>,
    pub reason: Option<String>,
    pub sensitive: bool,
    pub fields: Option<String>,
    pub details: Option<String>,
    pub source: String,
    pub access: Option<AuditAccess>,
}

/// An emergency access's ID, for its review, and its review's outcome, or none while it waits for one.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct AuditAccess {
    pub id: Uuid,
    pub outcome: Option<String>,
}

/// One emergency access as its review page shows it.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct EmergencyAccessView {
    pub id: Uuid,
    pub clinician: String,
    pub clinician_id: Uuid,
    pub patient_id: Uuid,
    pub reason: String,
    pub granted_at: String,
    pub expires_at: String,
    pub ended: bool,
    pub own: bool,
    pub events: Vec<EmergencyAccessEvent>,
    pub more_events: bool,
    pub review: Option<EmergencyAccessReviewed>,
    pub not_now: Option<String>,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct EmergencyAccessEvent {
    pub occurred_at: String,
    pub action: String,
    pub action_name: String,
    pub part: Option<String>,
    pub table: Option<String>,
    pub row_id: Option<Uuid>,
    pub site: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct EmergencyAccessReviewed {
    pub outcome: String,
    pub outcome_name: String,
    pub reviewer: String,
    pub reviewed_at: String,
    pub note: String,
}

/// A review, as the review page's form sends it.
#[derive(Serialize, Debug)]
struct ReviewRequest<'a> {
    outcome: Option<&'a str>,
    note: &'a str,
}

/// The administrator's items in the inbox, up to `limit`, and whether there are more.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct AdminInbox {
    pub items: Vec<AdminInboxItem>,
    pub more: bool,
    pub limit: i64,
}

/// One item: the patient by ID only; the access an emergency access item asks to be reviewed; the page's note beside
/// results no clinician could receive.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct AdminInboxItem {
    pub id: Uuid,
    pub kind: String,
    pub kind_name: String,
    pub summary: String,
    pub created_at: String,
    pub done_at: Option<String>,
    pub patient_id: Option<Uuid>,
    pub emergency_access_id: Option<Uuid>,
    pub note: Option<String>,
}

// The requests, on the sync client: each refused without a request for a session that isn't an administrator's.

/// Only an administrator's session is sent: signed out, the sign-in takes over; anyone else is refused here.
fn administrator(sync: &Sync, doing: &str) -> Result<(), Failed> {
    if sync.account().is_none() {
        return Err(Failed::Stopped {
            words: format!("Sign in to {doing}."),
        });
    }
    if !sync.is_admin() {
        return Err(Failed::Refused {
            words: NOT_ADMIN.to_owned(),
            fields: BTreeMap::new(),
        });
    }
    Ok(())
}

async fn get<T: DeserializeOwned>(sync: &Sync, doing: &str, path: &str) -> Result<T, Failed> {
    administrator(sync, doing)?;
    let answered = sync.get(doing, &format!("{ADMIN}{path}")).await?;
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

/// A write: sent at most once (Sync::post), and never again from here.
async fn post<B: Serialize, T: DeserializeOwned>(
    sync: &Sync,
    doing: &str,
    path: &str,
    body: Option<&B>,
) -> Result<T, Failed> {
    administrator(sync, doing)?;
    let answered = sync.post(doing, &format!("{ADMIN}{path}"), body).await?;
    for_the_same_session(sync, answered.token, answered.value)
}

async fn staff(sync: &Sync) -> Result<Vec<StaffMember>, Failed> {
    get(sync, "load the staff list", "/staff").await
}

async fn create_staff(
    sync: &Sync,
    email: &str,
    display_name: &str,
    clinician: bool,
    admin: bool,
) -> Result<SetupLink, Failed> {
    let member = NewStaffMember {
        email,
        display_name,
        clinician,
        admin,
    };
    post(sync, "create the account", "/staff", Some(&member)).await
}

async fn disable(sync: &Sync, id: Uuid) -> Result<AdminDone, Failed> {
    post(
        sync,
        "disable the account",
        &format!("/staff/{id}/disable"),
        NO_BODY,
    )
    .await
}

async fn enable(sync: &Sync, id: Uuid) -> Result<AdminDone, Failed> {
    post(
        sync,
        "enable the account",
        &format!("/staff/{id}/enable"),
        NO_BODY,
    )
    .await
}

async fn setup_link(sync: &Sync, id: Uuid) -> Result<SetupLink, Failed> {
    let path = format!("/staff/{id}/setup-link");
    post(sync, "make a new setup link", &path, NO_BODY).await
}

async fn reset_authenticator(sync: &Sync, id: Uuid) -> Result<AdminDone, Failed> {
    let path = format!("/staff/{id}/reset-authenticator");
    post(sync, "reset the authenticator", &path, NO_BODY).await
}

async fn desktop_sign_ins(sync: &Sync, id: Uuid) -> Result<DesktopSignInsSummary, Failed> {
    let path = format!("/staff/{id}/desktop-sign-ins");
    get(sync, "load the desktop sign-ins", &path).await
}

async fn revoke(sync: &Sync, id: Uuid) -> Result<DesktopSignInsRevoked, Failed> {
    let path = format!("/staff/{id}/desktop-sign-ins/revoke");
    post(sync, "revoke the desktop sign-ins", &path, NO_BODY).await
}

async fn audit(sync: &Sync, query: &AuditQuery) -> Result<AuditLogPage, Failed> {
    get(sync, "load the audit log", &audit_path(query)).await
}

/// The audit log's path with the filters given, by the audit page's names, each encoded.
fn audit_path(query: &AuditQuery) -> String {
    let mut url = Url::parse("http://audit.invalid/audit").expect("a valid URL");
    {
        let mut pairs = url.query_pairs_mut();
        for (name, value) in [
            ("action", &query.action),
            ("part", &query.part),
            ("actor", &query.actor),
            ("patient", &query.patient),
            ("from", &query.from),
            ("to", &query.to),
        ] {
            if let Some(value) = value.as_deref().map(str::trim).filter(|v| !v.is_empty()) {
                pairs.append_pair(name, value);
            }
        }
        if query.flagged {
            pairs.append_pair("flagged", "true");
        }
        for (name, value) in [("review", &query.review), ("before", &query.before)] {
            if let Some(value) = value.as_deref().filter(|v| !v.is_empty()) {
                pairs.append_pair(name, value);
            }
        }
    }
    match url.query() {
        Some(pairs) if !pairs.is_empty() => format!("/audit?{pairs}"),
        _ => "/audit".to_owned(),
    }
}

async fn emergency_access(sync: &Sync, id: Uuid) -> Result<EmergencyAccessView, Failed> {
    let path = format!("/emergency-access/{id}");
    get(sync, "load the access", &path).await
}

async fn review(
    sync: &Sync,
    id: Uuid,
    outcome: Option<&str>,
    note: &str,
) -> Result<EmergencyAccessView, Failed> {
    let path = format!("/emergency-access/{id}/review");
    let review = ReviewRequest { outcome, note };
    post(sync, "save the review", &path, Some(&review)).await
}

async fn inbox(sync: &Sync, done: bool) -> Result<AdminInbox, Failed> {
    let path = if done { "/inbox?done=true" } else { "/inbox" };
    get(sync, "load the inbox", path).await
}

// The commands. Each checks the lock first, as every command does, and afterwards hands a sign-in the server ended
// to the lock, and an update the server asked for to the update check, as download_panel does.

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

/// Runs a request for a command, as the module's comment above says, then hands what it heard to the rest of the app.
macro_rules! asked {
    ($app:expr, $handle:expr, |$sync:ident| $request:expr) => {{
        let answer = answered(&$app, |$sync| $request).await;
        $app.after_request(&$handle);
        answer
    }};
}

#[tauri::command]
pub async fn admin_staff(
    app: State<'_, App>,
    handle: AppHandle,
) -> Result<Vec<StaffMember>, Failed> {
    asked!(app, handle, |sync| staff(sync))
}

#[tauri::command]
pub async fn admin_create_staff(
    app: State<'_, App>,
    handle: AppHandle,
    email: String,
    display_name: String,
    clinician: bool,
    admin: bool,
) -> Result<SetupLink, Failed> {
    asked!(app, handle, |sync| create_staff(
        sync,
        &email,
        &display_name,
        clinician,
        admin
    ))
}

#[tauri::command]
pub async fn admin_disable(
    app: State<'_, App>,
    handle: AppHandle,
    id: Uuid,
) -> Result<AdminDone, Failed> {
    asked!(app, handle, |sync| disable(sync, id))
}

#[tauri::command]
pub async fn admin_enable(
    app: State<'_, App>,
    handle: AppHandle,
    id: Uuid,
) -> Result<AdminDone, Failed> {
    asked!(app, handle, |sync| enable(sync, id))
}

#[tauri::command]
pub async fn admin_setup_link(
    app: State<'_, App>,
    handle: AppHandle,
    id: Uuid,
) -> Result<SetupLink, Failed> {
    asked!(app, handle, |sync| setup_link(sync, id))
}

#[tauri::command]
pub async fn admin_reset_authenticator(
    app: State<'_, App>,
    handle: AppHandle,
    id: Uuid,
) -> Result<AdminDone, Failed> {
    asked!(app, handle, |sync| reset_authenticator(sync, id))
}

#[tauri::command]
pub async fn admin_desktop_sign_ins(
    app: State<'_, App>,
    handle: AppHandle,
    id: Uuid,
) -> Result<DesktopSignInsSummary, Failed> {
    asked!(app, handle, |sync| desktop_sign_ins(sync, id))
}

#[tauri::command]
pub async fn admin_revoke(
    app: State<'_, App>,
    handle: AppHandle,
    id: Uuid,
) -> Result<DesktopSignInsRevoked, Failed> {
    asked!(app, handle, |sync| revoke(sync, id))
}

#[tauri::command]
pub async fn admin_audit(
    app: State<'_, App>,
    handle: AppHandle,
    query: AuditQuery,
) -> Result<AuditLogPage, Failed> {
    asked!(app, handle, |sync| audit(sync, &query))
}

#[tauri::command]
pub async fn admin_emergency_access(
    app: State<'_, App>,
    handle: AppHandle,
    id: Uuid,
) -> Result<EmergencyAccessView, Failed> {
    asked!(app, handle, |sync| emergency_access(sync, id))
}

#[tauri::command]
pub async fn admin_review(
    app: State<'_, App>,
    handle: AppHandle,
    id: Uuid,
    outcome: Option<String>,
    note: String,
) -> Result<EmergencyAccessView, Failed> {
    asked!(app, handle, |sync| review(
        sync,
        id,
        outcome.as_deref(),
        &note
    ))
}

#[tauri::command]
pub async fn admin_inbox(
    app: State<'_, App>,
    handle: AppHandle,
    done: bool,
) -> Result<AdminInbox, Failed> {
    asked!(app, handle, |sync| inbox(sync, done))
}

#[cfg(test)]
mod tests {
    use keyring_core::api::CredentialStoreApi;
    use keyring_core::mock;
    use serde_json::{Value, json};

    use super::*;
    use crate::test_support::{FakeServer, HANG_UP, REVOKED_STATUS, nothing_there};

    const ACCOUNT: &str = "018f0000-0000-7000-8000-0000000000a1";
    const ACCESS: &str = "018f0000-0000-7000-8000-0000000000b1";

    /// A sync client for `servers`, signed in with `roles`, or signed out.
    fn signed_in(servers: &[&str], roles: Option<&[&str]>) -> Sync {
        let credentials = mock::Store::new().unwrap();
        let entry = credentials
            .build(crate::key::SERVICE, "server-session", None)
            .unwrap();
        if let Some(roles) = roles {
            let session = json!({ "token": "the-token", "displayName": "Admin Example",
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

    fn admin(servers: &[&str]) -> Sync {
        signed_in(servers, Some(&["Admin"]))
    }

    fn id() -> Uuid {
        ACCOUNT.parse().unwrap()
    }

    fn access_view() -> Value {
        json!({ "id": ACCESS, "clinician": "Dr. Example (clinician@example.com)", "clinicianId": ACCOUNT,
            "patientId": "018f0000-0000-7000-8000-0000000000d1", "reason": "Synthetic emergency.",
            "grantedAt": "2026-11-28T10:00:00+00:00", "expiresAt": "2026-11-28T11:00:00+00:00", "ended": true,
            "own": false, "events": [{ "occurredAt": "2026-11-28T10:01:00+00:00", "action": "read",
                "actionName": "Read", "part": "allergies", "table": null, "rowId": null, "site": "On-site" }],
            "moreEvents": false, "review": null, "notNow": null })
    }

    /// The API's answer to each request, as DesktopAdminApi gives it.
    fn the_api(request: &crate::test_support::Request) -> (u16, String) {
        let (method_and_path, _, _) = request;
        let path = method_and_path
            .split_once(' ')
            .unwrap()
            .1
            .trim_start_matches(ADMIN);
        let answer = match path {
            "/staff" if method_and_path.starts_with("GET") => json!([{
                "id": ACCOUNT, "displayName": "Dr. Example", "email": "clinician@example.com",
                "roles": ["Clinician"], "status": "Locked until 2026-11-29 12:00:00Z", "disabled": false,
                "lockedUntil": "2026-11-29T12:00:00+00:00", "setUp": true, "authenticator": true, "own": false }]),
            "/staff" => {
                json!({ "id": ACCOUNT, "link": "https://ehr.example.com:8443/account/setup?x=1" })
            }
            path if path.ends_with("/setup-link") => {
                json!({ "id": ACCOUNT, "link": "https://ehr.example.com:8443/account/setup?x=2" })
            }
            path if path.ends_with("/desktop-sign-ins") => json!({
                "id": ACCOUNT, "displayName": "Dr. Example", "unended": 2, "whatIsLost": "Lost.",
                "revokeNow": "Now.", "notNow": null }),
            path if path.ends_with("/revoke") => json!({ "revoked": 2, "message": "Revoked." }),
            path if path.starts_with("/audit") => json!({
                "events": [{ "id": ACCESS, "occurredAt": "2026-11-28T10:00:00+00:00", "actorId": ACCOUNT,
                    "actor": "Dr. Example", "action": "break_glass", "actionName": "Break the glass",
                    "patientId": "018f0000-0000-7000-8000-0000000000d1", "table": "break_glass_accesses",
                    "rowId": ACCESS, "part": null, "reason": "Synthetic emergency.", "sensitive": false,
                    "fields": null, "details": null, "source": "on_prem",
                    "access": { "id": ACCESS, "outcome": null } }],
                "more": true, "olderBefore": "2026-11-28T10:00:00+00:00",
                "actions": [{ "value": "break_glass", "name": "Break the glass" }], "parts": ["allergies"],
                "staff": [{ "value": ACCOUNT, "name": "Dr. Example" }] }),
            path if path.starts_with("/emergency-access/") => access_view(),
            path if path.starts_with("/inbox") => json!({ "items": [{
                "id": ACCESS, "kind": "emergency_access_review", "kindName": "Emergency access",
                "summary": "Review an emergency access.", "createdAt": "2026-11-28T11:00:00+00:00",
                "doneAt": null, "patientId": null, "emergencyAccessId": ACCESS, "note": null }],
                "more": false, "limit": 100 }),
            _ => json!({ "message": "Done." }),
        };
        (200, answer.to_string())
    }

    /// Each request goes with the method, path, query and body the API expects (DesktopAdminApi.MapDesktopAdmin), with
    /// the session's token, and the API's answer is read.
    #[tokio::test]
    async fn each_request_is_the_one_the_api_expects() {
        let server = FakeServer::start(the_api);
        let sync = admin(&[&server.url]);
        let id = id();
        let access: Uuid = ACCESS.parse().unwrap();

        let listed = staff(&sync).await.unwrap();
        assert_eq!(listed[0].status, "Locked until 2026-11-29 12:00:00Z");
        assert_eq!(listed[0].roles, ["Clinician"]);
        assert!(!listed[0].own && listed[0].authenticator);
        let created = create_staff(&sync, "new@example.com", "New Person", true, false)
            .await
            .unwrap();
        assert_eq!(
            created.link,
            "https://ehr.example.com:8443/account/setup?x=1"
        );
        assert_eq!(disable(&sync, id).await.unwrap().message, "Done.");
        assert_eq!(enable(&sync, id).await.unwrap().message, "Done.");
        assert!(setup_link(&sync, id).await.unwrap().link.ends_with("x=2"));
        assert_eq!(
            reset_authenticator(&sync, id).await.unwrap().message,
            "Done."
        );
        assert_eq!(desktop_sign_ins(&sync, id).await.unwrap().unended, 2);
        assert_eq!(revoke(&sync, id).await.unwrap().revoked, 2);
        let page = audit(&sync, &AuditQuery::default()).await.unwrap();
        assert_eq!(page.events[0].access.as_ref().unwrap().id, access);
        assert_eq!(
            page.older_before.as_deref(),
            Some("2026-11-28T10:00:00+00:00")
        );
        let filtered = AuditQuery {
            action: Some("break_glass".to_owned()),
            part: Some("".to_owned()),
            actor: Some(ACCOUNT.to_owned()),
            patient: Some(" 018f0000-0000-7000-8000-0000000000d1 ".to_owned()),
            from: Some("2026-11-01".to_owned()),
            to: Some("2026-11-29".to_owned()),
            flagged: true,
            review: Some("waiting".to_owned()),
            before: Some("2026-11-28T10:00:00+00:00".to_owned()),
        };
        audit(&sync, &filtered).await.unwrap();
        let view = emergency_access(&sync, access).await.unwrap();
        assert!(view.ended && view.review.is_none());
        review(
            &sync,
            access,
            Some("appropriate"),
            "Reviewed from the desktop app.",
        )
        .await
        .unwrap();
        let items = inbox(&sync, false).await.unwrap();
        assert_eq!(items.items[0].emergency_access_id, Some(access));
        inbox(&sync, true).await.unwrap();

        let none = || None;
        let expected = [
            ("GET /api/desktop/admin/staff".to_owned(), none()),
            (
                "POST /api/desktop/admin/staff".to_owned(),
                Some(
                    json!({ "email": "new@example.com", "displayName": "New Person", "clinician": true, "admin": false }),
                ),
            ),
            (
                format!("POST /api/desktop/admin/staff/{id}/disable"),
                none(),
            ),
            (format!("POST /api/desktop/admin/staff/{id}/enable"), none()),
            (
                format!("POST /api/desktop/admin/staff/{id}/setup-link"),
                none(),
            ),
            (
                format!("POST /api/desktop/admin/staff/{id}/reset-authenticator"),
                none(),
            ),
            (
                format!("GET /api/desktop/admin/staff/{id}/desktop-sign-ins"),
                none(),
            ),
            (
                format!("POST /api/desktop/admin/staff/{id}/desktop-sign-ins/revoke"),
                none(),
            ),
            ("GET /api/desktop/admin/audit".to_owned(), none()),
            (
                format!(
                    "GET /api/desktop/admin/audit?action=break_glass&actor={ACCOUNT}\
                     &patient=018f0000-0000-7000-8000-0000000000d1&from=2026-11-01&to=2026-11-29&flagged=true\
                     &review=waiting&before=2026-11-28T10%3A00%3A00%2B00%3A00"
                ),
                none(),
            ),
            (
                format!("GET /api/desktop/admin/emergency-access/{access}"),
                none(),
            ),
            (
                format!("POST /api/desktop/admin/emergency-access/{access}/review"),
                Some(json!({ "outcome": "appropriate", "note": "Reviewed from the desktop app." })),
            ),
            ("GET /api/desktop/admin/inbox".to_owned(), none()),
            ("GET /api/desktop/admin/inbox?done=true".to_owned(), none()),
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

    /// A session that isn't an administrator's is refused here, a clinician's included, and signed out the sign-in
    /// takes over: nothing reaches the network. An account with both roles is an administrator's.
    #[tokio::test]
    async fn only_an_administrators_session_is_sent() {
        let server = FakeServer::start(the_api);
        let clinician = signed_in(&[&server.url], Some(&["Clinician"]));
        let older = signed_in(&[&server.url], None);
        let refused = Failed::Refused {
            words: NOT_ADMIN.to_owned(),
            fields: BTreeMap::new(),
        };

        assert_eq!(staff(&clinician).await.unwrap_err(), refused);
        assert_eq!(disable(&clinician, id()).await.unwrap_err(), refused);
        assert_eq!(inbox(&clinician, false).await.unwrap_err(), refused);
        assert_eq!(
            staff(&older).await.unwrap_err(),
            Failed::Stopped {
                words: "Sign in to load the staff list.".to_owned()
            }
        );
        assert!(server.requests().is_empty(), "nothing sent");

        let both = signed_in(&[&server.url], Some(&["Admin", "Clinician"]));
        assert_eq!(staff(&both).await.unwrap().len(), 1);
    }

    /// Each failure kind reaches the page as its own kind: no server, an unconfirmed write, a refusal in the server's
    /// words with a form's field messages by field, the sign-in's end, and anything else.
    #[tokio::test]
    async fn each_failure_reaches_the_page_as_its_kind() {
        let address = nothing_there();
        let Failed::Unreachable { words } = staff(&admin(&[&address])).await.unwrap_err() else {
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
            disable(&admin(&[&not_saved.url]), id()).await.unwrap_err(),
            Failed::Unknown {
                words: "Not saved. The clinic's server can't be reached.".to_owned()
            }
        );

        let refuses = FakeServer::start(|request| {
            if request.0.ends_with("/staff") {
                (
                    400,
                    json!({ "title": "One or more validation errors occurred.", "status": 400,
                        "errors": { "email": ["The Email field is not a valid e-mail address."],
                            "roles": ["Choose at least one role."] } })
                    .to_string(),
                )
            } else if request.0.contains("/review") {
                (
                    409,
                    json!({ "problem": "This access is still in force. Review it once it ends." })
                        .to_string(),
                )
            } else if request.0.contains("/disable") {
                (
                    403,
                    json!({ "problem": "That account is not one you can change here." })
                        .to_string(),
                )
            } else {
                (429, "{}".to_owned())
            }
        });
        let sync = admin(&[&refuses.url]);
        assert_eq!(
            create_staff(&sync, "not an address", "Someone", false, false)
                .await
                .unwrap_err(),
            Failed::Refused {
                words: "The Email field is not a valid e-mail address. Choose at least one role."
                    .to_owned(),
                fields: BTreeMap::from([
                    (
                        "email".to_owned(),
                        vec!["The Email field is not a valid e-mail address.".to_owned()]
                    ),
                    (
                        "roles".to_owned(),
                        vec!["Choose at least one role.".to_owned()]
                    ),
                ]),
            }
        );
        assert_eq!(
            review(
                &sync,
                ACCESS.parse().unwrap(),
                Some("appropriate"),
                "A note long enough."
            )
            .await
            .unwrap_err(),
            Failed::Refused {
                words: "This access is still in force. Review it once it ends.".to_owned(),
                fields: BTreeMap::new(),
            }
        );
        assert_eq!(
            disable(&sync, id()).await.unwrap_err(),
            Failed::Refused {
                words: "That account is not one you can change here.".to_owned(),
                fields: BTreeMap::new(),
            }
        );
        assert_eq!(
            inbox(&sync, false).await.unwrap_err(),
            Failed::Problem {
                words: "Couldn't load the inbox. The server answered 429 Too Many Requests."
                    .to_owned()
            }
        );

        let revoked = FakeServer::start(|_| (REVOKED_STATUS, "{}".to_owned()));
        let sync = admin(&[&revoked.url]);
        assert!(matches!(
            staff(&sync).await.unwrap_err(),
            Failed::Stopped { .. }
        ));
        assert_eq!(
            sync.take_ending(),
            Some(crate::sync::Ending::Revoked),
            "handed on"
        );
    }

    /// An answer that arrives after the window locked, or after the administrator signed out, gives the page nothing,
    /// for a read and for a write alike (the write was made: there is only nothing to draw). Answered while nothing
    /// changed, it does.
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
                    sync: Ok(admin(&[&server.url])),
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
                        answered(&app, |sync| disable(sync, id())),
                        meanwhile_happens
                    );
                    done.map(|done| done.message)
                } else {
                    let (listed, ()) = tokio::join!(answered(&app, staff), meanwhile_happens);
                    listed.map(|staff| staff[0].email.clone())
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

    /// A write that isn't confirmed is sent once: not again to the same server nor to the next, by the request or by
    /// the command.
    #[tokio::test]
    async fn a_write_that_isnt_confirmed_is_not_sent_again() {
        let next = FakeServer::start(the_api);
        for status in [503, HANG_UP] {
            let first = FakeServer::start(move |_| (status, "{}".to_owned()));
            let sync = admin(&[&first.url, &next.url]);

            for write in [
                revoke(&sync, id()).await.map(|_| ()),
                create_staff(&sync, "new@example.com", "New Person", true, false)
                    .await
                    .map(|_| ()),
                review(
                    &sync,
                    ACCESS.parse().unwrap(),
                    Some("appropriate"),
                    "A note long enough.",
                )
                .await
                .map(|_| ()),
            ] {
                assert!(matches!(write, Err(Failed::Unknown { .. })), "{status}");
            }
            assert_eq!(first.requests().len(), 3, "{status}: each once");
        }
        assert!(next.requests().is_empty(), "never to the next server");
    }
}
