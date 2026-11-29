//! The schedule's requests (frontend/js/schedule/): one command per request of the server's schedule API
//! (src/Ehr.Web/Api/Desktop/DesktopScheduleApi.cs, its JSON in DesktopScheduleContract.cs, camelCase on the wire), each
//! asked for by the person on a screen, never by the background round (sync.rs): a clinician's day, one appointment and
//! its four changes, and booking. The server decides who may see and change what, and records it, as for the web's
//! schedule pages; each command checks the lock and that the session is a clinician's before it asks and again when
//! the answer arrives (asking.rs).
//!
//! Nothing of the schedule is stored on this computer: each screen asks the server whenever it's shown, so with no
//! server it says it needs one. A write is sent at most once (Sync::post); when it isn't confirmed, the screen reloads
//! so the person sees whether it was applied. Days and times are the clinic's, written by the server: nothing here
//! works one out from this computer's clock or zone.

use reqwest::Url;
use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, State};
use uuid::Uuid;

use crate::App;
use crate::asking::{self, Failed, Role, asked};
use crate::sync::Sync;

/// Where the schedule's day is, under the desktop API.
const SCHEDULE: &str = "/api/desktop/schedule";

/// Where one patient's appointments are, under the patients API.
fn appointments(patient: Uuid) -> String {
    format!("/api/desktop/patients/{patient}/appointments")
}

// The JSON, as DesktopScheduleContract.cs defines it. Times are the server's, in UTC, as strings; what is written on the
// clinic's clock comes written.

/// Which copy answered, its snapshot's watermark, and its WAL position when the server names one.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct Copy {
    pub site: String,
    pub watermark: String,
    #[serde(default)]
    pub position: Option<String>,
}

/// A clinician one can book with, and whose day can be shown.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct Clinician {
    pub id: Uuid,
    pub name: String,
}

/// A clinician's day, as the schedule page shows it.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ScheduleDay {
    pub day: String,
    pub heading: String,
    pub previous_day: String,
    pub next_day: String,
    pub clinician: Uuid,
    pub clinicians: Vec<Clinician>,
    pub appointments: Vec<Scheduled>,
    pub copy: Copy,
    pub clinic_time_zone: String,
}

/// One row of the day. No reason for a colleague's patient off this clinician's panel, as the page leaves it out.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Scheduled {
    pub id: Uuid,
    pub patient_id: Uuid,
    pub patient_name: String,
    pub patient_mrn: String,
    pub starts_at: String,
    pub minutes: i32,
    pub time: String,
    #[serde(default)]
    pub reason: Option<String>,
    pub status: String,
    pub status_name: String,
}

/// What an older server, which doesn't say whether a button is offered, is taken to say: that it is.
fn offered() -> bool {
    true
}

/// One appointment, as its page shows it, with what can be done with it.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct AppointmentView {
    pub appointment: Appointment,
    pub patient: Patient,
    pub can_change: bool,
    /// Whether "Check in" is offered now (the appointment's day on the clinic's clock), and "Mark as a no-show" (once its
    /// start has passed); each only where `can_change` is. A server older than these fields doesn't send them: then
    /// they default to true, so the buttons show as they did before (under `can_change`) and the server still refuses
    /// what its rules refuse.
    #[serde(default = "offered")]
    pub can_check_in: bool,
    #[serde(default = "offered")]
    pub can_no_show: bool,
    #[serde(default)]
    pub note: Option<String>,
    pub form: WhenForm,
    #[serde(default)]
    pub copy: Option<Copy>,
    pub clinic_time_zone: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Appointment {
    pub id: Uuid,
    pub patient_id: Uuid,
    pub clinician_id: Uuid,
    pub clinician: String,
    pub starts_at: String,
    pub minutes: i32,
    pub when: String,
    pub day: String,
    pub time: String,
    pub reason: String,
    pub status: String,
    pub status_name: String,
    #[serde(default)]
    pub cancel_reason: Option<String>,
    pub version: i32,
}

/// The patient as the appointment page's banner names them.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Patient {
    pub id: Uuid,
    pub family_name: String,
    pub given_name: String,
    pub mrn: String,
    pub birth_date: String,
    pub allergies: Vec<String>,
    pub allergy_status: String,
}

/// What the day, time, length and reason fields offer.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct WhenForm {
    pub lengths: Vec<i32>,
    pub time_label: String,
    pub reason_max_length: i32,
    pub cancel_reason_max_length: i32,
}

/// The booking page's form, and what it opens with.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct BookingForm {
    pub patient: Patient,
    pub clinicians: Vec<Clinician>,
    pub clinician: Uuid,
    pub day: String,
    pub minutes: i32,
    pub form: WhenForm,
    pub copy: Copy,
    pub clinic_time_zone: String,
}

/// A change saved: the page's words for it, and the appointment as it now is, unless the caller can no longer read it
/// (their chart closed meanwhile): the change stands all the same.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct Saved {
    pub message: String,
    #[serde(default)]
    pub appointment: Option<AppointmentView>,
}

/// A booking saved, and the words for it.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct Booked {
    pub message: String,
}

#[derive(Serialize, Debug)]
struct Version {
    version: i32,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct Reschedule<'a> {
    version: i32,
    day: &'a str,
    time: &'a str,
    minutes: Option<i32>,
    reason: &'a str,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct Cancel<'a> {
    version: i32,
    cancel_reason: &'a str,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct Booking<'a> {
    clinician: Option<Uuid>,
    day: &'a str,
    time: &'a str,
    minutes: Option<i32>,
    reason: &'a str,
}

// The requests, on the sync client: each refused without a request for a session that isn't a clinician's, and
// answered only to the session that asked (asking.rs).

async fn get<T: DeserializeOwned>(sync: &Sync, doing: &str, path: &str) -> Result<T, Failed> {
    asking::get(sync, Role::Clinician, doing, path).await
}

/// A write: sent at most once (Sync::post), and never again from here.
async fn post<B: Serialize, T: DeserializeOwned>(
    sync: &Sync,
    doing: &str,
    path: &str,
    body: &B,
) -> Result<T, Failed> {
    asking::post(sync, Role::Clinician, doing, path, Some(body)).await
}

async fn day(
    sync: &Sync,
    clinician: Option<Uuid>,
    day: Option<&str>,
) -> Result<ScheduleDay, Failed> {
    get(sync, "load the schedule", &day_path(clinician, day)).await
}

/// The day's path with the clinician and day given, each encoded; empty ones left out, for the server's defaults.
fn day_path(clinician: Option<Uuid>, day: Option<&str>) -> String {
    let mut url = Url::parse("http://schedule.invalid/").expect("a valid URL");
    {
        let mut pairs = url.query_pairs_mut();
        if let Some(clinician) = clinician {
            pairs.append_pair("clinician", &clinician.to_string());
        }
        if let Some(day) = day.map(str::trim).filter(|day| !day.is_empty()) {
            pairs.append_pair("day", day);
        }
    }
    match url.query() {
        Some(pairs) if !pairs.is_empty() => format!("{SCHEDULE}?{pairs}"),
        _ => SCHEDULE.to_owned(),
    }
}

async fn appointment(
    sync: &Sync,
    patient: Uuid,
    appointment: Uuid,
) -> Result<AppointmentView, Failed> {
    let path = format!("{}/{appointment}", appointments(patient));
    get(sync, "load the appointment", &path).await
}

async fn check_in(
    sync: &Sync,
    patient: Uuid,
    appointment: Uuid,
    version: i32,
) -> Result<Saved, Failed> {
    let path = format!("{}/{appointment}/check-in", appointments(patient));
    post(sync, "check the patient in", &path, &Version { version }).await
}

async fn no_show(
    sync: &Sync,
    patient: Uuid,
    appointment: Uuid,
    version: i32,
) -> Result<Saved, Failed> {
    let path = format!("{}/{appointment}/no-show", appointments(patient));
    post(sync, "mark the no-show", &path, &Version { version }).await
}

async fn reschedule(
    sync: &Sync,
    patient: Uuid,
    appointment: Uuid,
    change: Reschedule<'_>,
) -> Result<Saved, Failed> {
    let path = format!("{}/{appointment}/reschedule", appointments(patient));
    post(sync, "save the new time", &path, &change).await
}

async fn cancel(
    sync: &Sync,
    patient: Uuid,
    appointment: Uuid,
    version: i32,
    cancel_reason: &str,
) -> Result<Saved, Failed> {
    let path = format!("{}/{appointment}/cancel", appointments(patient));
    let body = Cancel {
        version,
        cancel_reason,
    };
    post(sync, "cancel the appointment", &path, &body).await
}

async fn booking_form(sync: &Sync, patient: Uuid) -> Result<BookingForm, Failed> {
    let path = format!("{}/new", appointments(patient));
    get(sync, "load the booking form", &path).await
}

async fn book(sync: &Sync, patient: Uuid, booking: Booking<'_>) -> Result<Booked, Failed> {
    post(
        sync,
        "book the appointment",
        &appointments(patient),
        &booking,
    )
    .await
}

// The commands. Each checks the lock before its request and again when the answer arrives, and afterwards hands a
// sign-in the server ended to the lock, and an update the server asked for to the update check (asking.rs).

#[tauri::command]
pub async fn schedule_day(
    app: State<'_, App>,
    handle: AppHandle,
    clinician: Option<Uuid>,
    day: Option<String>,
) -> Result<ScheduleDay, Failed> {
    asked!(app, handle, |sync| self::day(
        sync,
        clinician,
        day.as_deref()
    ))
}

#[tauri::command]
pub async fn schedule_appointment(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    appointment: Uuid,
) -> Result<AppointmentView, Failed> {
    asked!(app, handle, |sync| self::appointment(
        sync,
        patient,
        appointment
    ))
}

#[tauri::command]
pub async fn schedule_check_in(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    appointment: Uuid,
    version: i32,
) -> Result<Saved, Failed> {
    asked!(app, handle, |sync| check_in(
        sync,
        patient,
        appointment,
        version
    ))
}

#[tauri::command]
pub async fn schedule_no_show(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    appointment: Uuid,
    version: i32,
) -> Result<Saved, Failed> {
    asked!(app, handle, |sync| no_show(
        sync,
        patient,
        appointment,
        version
    ))
}

#[tauri::command]
#[allow(clippy::too_many_arguments)]
pub async fn schedule_reschedule(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    appointment: Uuid,
    version: i32,
    day: String,
    time: String,
    minutes: Option<i32>,
    reason: String,
) -> Result<Saved, Failed> {
    asked!(app, handle, |sync| reschedule(
        sync,
        patient,
        appointment,
        Reschedule {
            version,
            day: &day,
            time: &time,
            minutes,
            reason: &reason,
        }
    ))
}

#[tauri::command]
pub async fn schedule_cancel(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    appointment: Uuid,
    version: i32,
    cancel_reason: String,
) -> Result<Saved, Failed> {
    asked!(app, handle, |sync| cancel(
        sync,
        patient,
        appointment,
        version,
        &cancel_reason
    ))
}

#[tauri::command]
pub async fn schedule_booking_form(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
) -> Result<BookingForm, Failed> {
    asked!(app, handle, |sync| booking_form(sync, patient))
}

#[tauri::command]
#[allow(clippy::too_many_arguments)]
pub async fn schedule_book(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    clinician: Option<Uuid>,
    day: String,
    time: String,
    minutes: Option<i32>,
    reason: String,
) -> Result<Booked, Failed> {
    asked!(app, handle, |sync| book(
        sync,
        patient,
        Booking {
            clinician,
            day: &day,
            time: &time,
            minutes,
            reason: &reason,
        }
    ))
}

#[cfg(test)]
mod tests {
    use std::collections::BTreeMap;

    use keyring_core::api::CredentialStoreApi;
    use keyring_core::mock;
    use serde_json::{Value, json};

    use super::*;
    use crate::asking::{NOT_CLINICIAN, SIGNED_OUT, answered};
    use crate::test_support::{FakeServer, HANG_UP, REVOKED_STATUS, nothing_there};

    const ACCOUNT: &str = "018f0000-0000-7000-8000-0000000000a1";
    const PATIENT: &str = "018f0000-0000-7000-8000-0000000000c1";
    const APPOINTMENT: &str = "018f0000-0000-7000-8000-0000000000e1";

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

    fn clinician(servers: &[&str]) -> Sync {
        signed_in(servers, Some(&["Clinician"]))
    }

    fn patient() -> Uuid {
        PATIENT.parse().unwrap()
    }

    fn appointment_id() -> Uuid {
        APPOINTMENT.parse().unwrap()
    }

    fn copy() -> Value {
        json!({ "site": "on_prem", "watermark": "1234", "position": "16/B374D848" })
    }

    fn form() -> Value {
        json!({ "lengths": [10, 15, 20, 30, 45, 60], "timeLabel": "Time, clinic time", "reasonMaxLength": 200,
            "cancelReasonMaxLength": 500 })
    }

    fn patient_json() -> Value {
        json!({ "id": PATIENT, "familyName": "Booked", "givenName": "Synthetic", "mrn": "MRN-1",
            "birthDate": "1970-03-04", "allergies": ["Penicillin"], "allergyStatus": "listed" })
    }

    fn appointment_json() -> Value {
        json!({ "appointment": { "id": APPOINTMENT, "patientId": PATIENT, "clinicianId": ACCOUNT,
                "clinician": "Dr. Example", "startsAt": "2026-12-01T15:30:00+00:00", "minutes": 20,
                "when": "Tuesday, December 1, 2026, 09:30 to 09:50 CST", "day": "2026-12-01", "time": "09:30",
                "reason": "Synthetic: check", "status": "booked", "statusName": "Booked", "version": 3 },
            "patient": patient_json(), "canChange": true, "form": form(), "copy": copy(),
            "clinicTimeZone": "America/Chicago" })
    }

    /// The API's answer to each request, as DesktopScheduleApi gives it.
    fn the_api(request: &crate::test_support::Request) -> (u16, String) {
        let (method_and_path, _, _) = request;
        let (method, path) = method_and_path.split_once(' ').unwrap();
        let answer = match (method, path) {
            ("GET", path) if path.starts_with(SCHEDULE) => json!({
                "day": "2026-12-01", "heading": "Tuesday, December 1, 2026", "previousDay": "2026-11-30",
                "nextDay": "2026-12-02", "clinician": ACCOUNT, "clinicians": [{ "id": ACCOUNT, "name": "Dr. Example" }],
                "appointments": [{ "id": APPOINTMENT, "patientId": PATIENT, "patientName": "Booked, Synthetic",
                    "patientMrn": "MRN-1", "startsAt": "2026-12-01T15:30:00+00:00", "minutes": 20,
                    "time": "09:30 to 09:50 CST", "status": "booked", "statusName": "Booked" }],
                "copy": copy(), "clinicTimeZone": "America/Chicago" }),
            ("GET", path) if path.ends_with("/new") => json!({
                "patient": patient_json(), "clinicians": [{ "id": ACCOUNT, "name": "Dr. Example" }],
                "clinician": ACCOUNT, "day": "2026-12-01", "minutes": 20, "form": form(), "copy": copy(),
                "clinicTimeZone": "America/Chicago" }),
            ("GET", _) => appointment_json(),
            ("POST", path) if path.ends_with("/appointments") => {
                json!({ "message": "Appointment booked." })
            }
            ("POST", path) if path.ends_with("/no-show") => {
                json!({ "message": "Marked as a no-show." })
            }
            _ => json!({ "message": "Checked in.", "appointment": appointment_json() }),
        };
        (200, answer.to_string())
    }

    /// The two buttons as the server says them, and true when it doesn't (an older server).
    #[test]
    fn the_buttons_are_as_the_server_says_and_offered_when_it_says_nothing() {
        let mut answer = appointment_json();
        answer["canCheckIn"] = json!(false);
        answer["canNoShow"] = json!(true);
        let shown: AppointmentView = serde_json::from_value(answer).unwrap();
        assert_eq!((shown.can_check_in, shown.can_no_show), (false, true));
        let page = serde_json::to_value(&shown).unwrap();
        assert_eq!(
            (&page["canCheckIn"], &page["canNoShow"]),
            (&json!(false), &json!(true))
        );

        let older: AppointmentView = serde_json::from_value(appointment_json()).unwrap();
        assert!(older.can_check_in && older.can_no_show);
    }

    /// Each request goes with the method, path, query and body the API expects (DesktopScheduleApi.MapDesktopSchedule),
    /// with the session's token, and the API's answer is read.
    #[tokio::test]
    async fn each_request_is_the_one_the_api_expects() {
        let server = FakeServer::start(the_api);
        let sync = clinician(&[&server.url]);
        let (patient, id) = (patient(), appointment_id());
        let account: Uuid = ACCOUNT.parse().unwrap();

        let today = day(&sync, None, None).await.unwrap();
        assert_eq!(today.appointments[0].time, "09:30 to 09:50 CST");
        assert_eq!(today.appointments[0].reason, None);
        assert_eq!(today.clinicians[0].name, "Dr. Example");
        day(&sync, Some(account), Some(" 2026-12-01 "))
            .await
            .unwrap();
        day(&sync, None, Some("")).await.unwrap();
        let shown = appointment(&sync, patient, id).await.unwrap();
        assert_eq!(shown.appointment.version, 3);
        assert_eq!(
            shown
                .copy
                .as_ref()
                .and_then(|copy| copy.position.as_deref()),
            Some("16/B374D848")
        );
        assert_eq!(shown.patient.allergies, ["Penicillin"]);
        assert!(shown.can_change && shown.note.is_none());
        // This answer, as an older server's, doesn't say: the buttons are offered.
        assert!(shown.can_check_in && shown.can_no_show);
        assert_eq!(
            check_in(&sync, patient, id, 3).await.unwrap().message,
            "Checked in."
        );
        // Saved, though the caller can no longer read it: the words alone.
        let saved = no_show(&sync, patient, id, 3).await.unwrap();
        assert_eq!(
            (saved.message.as_str(), saved.appointment),
            ("Marked as a no-show.", None)
        );
        let change = Reschedule {
            version: 3,
            day: "2026-12-02",
            time: "10:00",
            minutes: Some(30),
            reason: "Synthetic: moved",
        };
        reschedule(&sync, patient, id, change).await.unwrap();
        cancel(&sync, patient, id, 3, "Synthetic: unwell")
            .await
            .unwrap();
        let opened = booking_form(&sync, patient).await.unwrap();
        assert_eq!((opened.clinician, opened.minutes), (account, 20));
        let booking = Booking {
            clinician: Some(account),
            day: "2026-12-03",
            time: "08:15",
            minutes: Some(15),
            reason: "Synthetic: new",
        };
        assert_eq!(
            book(&sync, patient, booking).await.unwrap().message,
            "Appointment booked."
        );

        let none = || None;
        let base = format!("/api/desktop/patients/{patient}/appointments");
        let expected = [
            ("GET /api/desktop/schedule".to_owned(), none()),
            (
                format!("GET /api/desktop/schedule?clinician={ACCOUNT}&day=2026-12-01"),
                none(),
            ),
            ("GET /api/desktop/schedule".to_owned(), none()),
            (format!("GET {base}/{id}"), none()),
            (
                format!("POST {base}/{id}/check-in"),
                Some(json!({ "version": 3 })),
            ),
            (
                format!("POST {base}/{id}/no-show"),
                Some(json!({ "version": 3 })),
            ),
            (
                format!("POST {base}/{id}/reschedule"),
                Some(
                    json!({ "version": 3, "day": "2026-12-02", "time": "10:00", "minutes": 30, "reason": "Synthetic: moved" }),
                ),
            ),
            (
                format!("POST {base}/{id}/cancel"),
                Some(json!({ "version": 3, "cancelReason": "Synthetic: unwell" })),
            ),
            (format!("GET {base}/new"), none()),
            (
                format!("POST {base}"),
                Some(
                    json!({ "clinician": ACCOUNT, "day": "2026-12-03", "time": "08:15", "minutes": 15, "reason": "Synthetic: new" }),
                ),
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

    /// A session that isn't a clinician's is refused here, an administrator's included, and signed out the sign-in
    /// takes over: nothing reaches the network. An account with both roles is a clinician's.
    #[tokio::test]
    async fn only_a_clinicians_session_is_sent() {
        let server = FakeServer::start(the_api);
        let admin = signed_in(&[&server.url], Some(&["Admin"]));
        let older = signed_in(&[&server.url], None);
        let refused = Failed::Refused {
            words: NOT_CLINICIAN.to_owned(),
            fields: BTreeMap::new(),
        };

        assert_eq!(day(&admin, None, None).await.unwrap_err(), refused);
        assert_eq!(
            check_in(&admin, patient(), appointment_id(), 1)
                .await
                .unwrap_err(),
            refused
        );
        assert_eq!(booking_form(&admin, patient()).await.unwrap_err(), refused);
        assert_eq!(
            day(&older, None, None).await.unwrap_err(),
            Failed::Stopped {
                words: "Sign in to load the schedule.".to_owned()
            }
        );
        assert!(server.requests().is_empty(), "nothing sent");

        let both = signed_in(&[&server.url], Some(&["Admin", "Clinician"]));
        assert_eq!(day(&both, None, None).await.unwrap().appointments.len(), 1);
    }

    /// Each failure kind reaches the page as its own kind: no server, an unconfirmed write, a refusal in the server's
    /// words with a form's field messages by field (a 400, and the 409 of a time already booked), the chart's refusal,
    /// a stale version's, the sign-in's end, and anything else.
    #[tokio::test]
    async fn each_failure_reaches_the_page_as_its_kind() {
        let address = nothing_there();
        let Failed::Unreachable { words } =
            day(&clinician(&[&address]), None, None).await.unwrap_err()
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
            no_show(
                &clinician(&[&not_saved.url]),
                patient(),
                appointment_id(),
                1
            )
            .await
            .unwrap_err(),
            Failed::Unknown {
                words: "Not saved. The clinic's server can't be reached.".to_owned()
            }
        );

        let refuses = FakeServer::start(|request| {
            if request.0.ends_with("/reschedule") {
                (
                    400,
                    json!({ "title": "One or more validation errors occurred.", "status": 400,
                        "errors": { "day": ["Day and time must be in the future."],
                            "reason": ["Reason is required."] } })
                    .to_string(),
                )
            } else if request.0.starts_with("POST") && request.0.ends_with("/appointments") {
                (
                    409,
                    json!({ "title": "One or more validation errors occurred.", "status": 409,
                        "errors": { "time": ["This clinician is already booked at that time."] } })
                    .to_string(),
                )
            } else if request.0.ends_with("/no-show") {
                (
                    409,
                    json!({ "problem": "This appointment changed while the page was open.",
                        "code": "appointment-changed" })
                    .to_string(),
                )
            } else if request.0.ends_with("/new") {
                (
                    403,
                    json!({ "problem": "Not one of your patients. Breaking the glass needs the clinic's server.",
                        "code": "not-on-panel" })
                    .to_string(),
                )
            } else {
                (429, "{}".to_owned())
            }
        });
        let sync = clinician(&[&refuses.url]);
        let change = Reschedule {
            version: 1,
            day: "2020-01-01",
            time: "09:00",
            minutes: Some(20),
            reason: " ",
        };
        assert_eq!(
            reschedule(&sync, patient(), appointment_id(), change)
                .await
                .unwrap_err(),
            Failed::Refused {
                words: "Day and time must be in the future. Reason is required.".to_owned(),
                fields: BTreeMap::from([
                    (
                        "day".to_owned(),
                        vec!["Day and time must be in the future.".to_owned()]
                    ),
                    ("reason".to_owned(), vec!["Reason is required.".to_owned()]),
                ]),
            }
        );
        let booking = Booking {
            clinician: None,
            day: "2026-12-03",
            time: "08:15",
            minutes: None,
            reason: "Synthetic: new",
        };
        assert_eq!(
            book(&sync, patient(), booking).await.unwrap_err(),
            Failed::Refused {
                words: "This clinician is already booked at that time.".to_owned(),
                fields: BTreeMap::from([(
                    "time".to_owned(),
                    vec!["This clinician is already booked at that time.".to_owned()]
                )]),
            }
        );
        assert_eq!(
            no_show(&sync, patient(), appointment_id(), 1)
                .await
                .unwrap_err(),
            Failed::Refused {
                words: "This appointment changed while the page was open.".to_owned(),
                fields: BTreeMap::new(),
            }
        );
        assert_eq!(
            booking_form(&sync, patient()).await.unwrap_err(),
            Failed::Refused {
                words: "Not one of your patients. Breaking the glass needs the clinic's server."
                    .to_owned(),
                fields: BTreeMap::new(),
            }
        );
        assert_eq!(
            appointment(&sync, patient(), appointment_id())
                .await
                .unwrap_err(),
            Failed::Problem {
                words: "Couldn't load the appointment. The server answered 429 Too Many Requests."
                    .to_owned()
            }
        );

        let revoked = FakeServer::start(|_| (REVOKED_STATUS, "{}".to_owned()));
        let sync = clinician(&[&revoked.url]);
        assert!(matches!(
            day(&sync, None, None).await.unwrap_err(),
            Failed::Stopped { .. }
        ));
        assert_eq!(
            sync.take_ending(),
            Some(crate::sync::Ending::Revoked),
            "handed on"
        );
    }

    /// A read passes over a server that answers 5xx to the next, as every read does; the cloud app's 503 while it
    /// can't reach the clinic is one.
    #[tokio::test]
    async fn a_read_goes_on_to_the_next_server() {
        let down = FakeServer::start(|_| (503, "{}".to_owned()));
        let next = FakeServer::start(the_api);
        let sync = clinician(&[&down.url, &next.url]);

        assert_eq!(
            appointment(&sync, patient(), appointment_id())
                .await
                .unwrap()
                .appointment
                .id,
            appointment_id()
        );
        assert_eq!((down.requests().len(), next.requests().len()), (1, 1));
    }

    /// An answer that arrives after the window locked, or after the clinician signed out, gives the page nothing, for
    /// a read and for a write alike (the write was made: there is only nothing to draw). Answered while nothing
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
                    sync: Ok(clinician(&[&server.url])),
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
                        answered(&app, |sync| check_in(sync, patient(), appointment_id(), 3)),
                        meanwhile_happens
                    );
                    done.map(|done| done.message)
                } else {
                    let (shown, ()) = tokio::join!(
                        answered(&app, |sync| day(sync, None, None)),
                        meanwhile_happens
                    );
                    shown.map(|day| day.heading)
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

    /// A write that isn't confirmed is sent once: not again to the same server nor to the next.
    #[tokio::test]
    async fn a_write_that_isnt_confirmed_is_not_sent_again() {
        let next = FakeServer::start(the_api);
        for status in [503, HANG_UP] {
            let first = FakeServer::start(move |_| (status, "{}".to_owned()));
            let sync = clinician(&[&first.url, &next.url]);
            let (patient, id) = (patient(), appointment_id());
            let change = Reschedule {
                version: 1,
                day: "2026-12-02",
                time: "10:00",
                minutes: Some(20),
                reason: "Synthetic",
            };
            let booking = Booking {
                clinician: None,
                day: "2026-12-03",
                time: "08:15",
                minutes: Some(20),
                reason: "Synthetic",
            };

            for write in [
                check_in(&sync, patient, id, 1).await.map(|_| ()),
                no_show(&sync, patient, id, 1).await.map(|_| ()),
                reschedule(&sync, patient, id, change).await.map(|_| ()),
                cancel(&sync, patient, id, 1, "Synthetic").await.map(|_| ()),
                book(&sync, patient, booking).await.map(|_| ()),
            ] {
                assert!(matches!(write, Err(Failed::Unknown { .. })), "{status}");
            }
            assert_eq!(first.requests().len(), 5, "{status}: each once");
        }
        assert!(next.requests().is_empty(), "never to the next server");
    }
}
