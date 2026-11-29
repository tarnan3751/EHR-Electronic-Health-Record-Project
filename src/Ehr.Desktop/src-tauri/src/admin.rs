//! The administrator's screens' requests (frontend/js/admin/): one command per request of the server's administration
//! API (src/Ehr.Web/Api/Desktop/DesktopAdminApi.cs, its JSON in DesktopAdminContract.cs, camelCase on the wire), each
//! asked for by the person on a screen, never by the background round (sync.rs). The server decides what an
//! administrator may do, and records it; each command checks the lock and that the session is an administrator's
//! before it asks, only so that the page gets a clean answer without a request.
//!
//! Nothing administrative is stored on this computer: not the staff, the audit log, an emergency access or its review,
//! nor the inbox. Each screen asks the server whenever it's shown, so there is no offline version of these screens:
//! with no server, a screen says it needs one.

use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, State};
use uuid::Uuid;

use crate::App;
use crate::asking::{self, Failed, Role, asked, flag, given, with_query};
use crate::sync::Sync;
use crate::sync::request::NO_BODY;

/// Where the administration API is, under the desktop API.
const ADMIN: &str = "/api/desktop/admin";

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
#[serde(rename_all = "camelCase")]
pub struct AdminInbox {
    pub items: Vec<AdminInboxItem>,
    pub more: bool,
    pub limit: i64,
    /// The clinic's time zone, an IANA name, which the page writes the items' times in; none from an older server.
    #[serde(default)]
    pub clinic_time_zone: Option<String>,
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

// The requests, on the sync client: each refused without a request for a session that isn't an administrator's, and
// answered only to the session that asked (asking.rs).

async fn get<T: DeserializeOwned>(sync: &Sync, doing: &str, path: &str) -> Result<T, Failed> {
    asking::get(sync, Role::Admin, doing, &format!("{ADMIN}{path}")).await
}

/// A write: sent at most once (Sync::post), and never again from here.
async fn post<B: Serialize, T: DeserializeOwned>(
    sync: &Sync,
    doing: &str,
    path: &str,
    body: Option<&B>,
) -> Result<T, Failed> {
    asking::post(sync, Role::Admin, doing, &format!("{ADMIN}{path}"), body).await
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
    // The review and the page's cursor are the server's own values: sent untrimmed.
    fn token(value: &Option<String>) -> Option<&str> {
        value.as_deref().filter(|value| !value.is_empty())
    }
    let path = with_query(
        "/audit",
        &[
            ("action", given(query.action.as_deref())),
            ("part", given(query.part.as_deref())),
            ("actor", given(query.actor.as_deref())),
            ("patient", given(query.patient.as_deref())),
            ("from", given(query.from.as_deref())),
            ("to", given(query.to.as_deref())),
            ("flagged", flag(query.flagged)),
            ("review", token(&query.review)),
            ("before", token(&query.before)),
        ],
    );
    get(sync, "load the audit log", &path).await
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
    let path = with_query("/inbox", &[("done", flag(done))]);
    get(sync, "load the inbox", &path).await
}

// The commands. Each checks the lock before its request and again when the answer arrives, and afterwards hands a
// sign-in the server ended to the lock, and an update the server asked for to the update check (asking.rs).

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
    use std::collections::BTreeMap;

    use serde_json::{Value, json};

    use super::*;
    use crate::asking::NOT_ADMIN;
    use crate::test_support::{ACCOUNT, FakeServer, admin, signed_in};

    const ACCESS: &str = "018f0000-0000-7000-8000-0000000000b1";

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
                "more": false, "limit": 100, "clinicTimeZone": "America/Chicago" }),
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
        assert_eq!(items.clinic_time_zone.as_deref(), Some("America/Chicago"));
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

    /// These screens' requests go through asking.rs as Role::Admin: a clinician's session is refused, with nothing
    /// sent.
    #[tokio::test]
    async fn only_an_administrators_session_is_sent() {
        let server = FakeServer::start(the_api);
        let clinician = signed_in(&[&server.url], Some(&["Clinician"]));
        let refused = Failed::Refused {
            words: NOT_ADMIN.to_owned(),
            fields: BTreeMap::new(),
        };

        assert_eq!(staff(&clinician).await.unwrap_err(), refused);
        assert_eq!(disable(&clinician, id()).await.unwrap_err(), refused);
        assert_eq!(inbox(&clinician, false).await.unwrap_err(), refused);
        assert!(server.requests().is_empty(), "nothing sent");
    }

    /// An older server's inbox names no clinic time zone: it still reads, with none.
    #[test]
    fn an_inbox_without_a_zone_still_reads() {
        let older: AdminInbox =
            serde_json::from_value(json!({ "items": [], "more": false, "limit": 100 })).unwrap();
        assert_eq!(older.clinic_time_zone, None);
    }
}
