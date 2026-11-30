//! The schedule (frontend/js/schedule/): a clinician's day, an appointment and its four changes, and booking; one
//! command per request of DesktopScheduleApi.cs (its JSON in DesktopScheduleContract.cs), each made as asking.rs says.
//! Nothing is kept on this computer: with no server, a screen says it needs one. Days and times are the clinic's, as
//! the server wrote them: nothing here works one out from this computer's clock or zone.

use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, State};
use uuid::Uuid;

use crate::App;
use crate::api::CopyOf;
use crate::asking::{self, Failed, Role, asked, given, with_query};
use crate::sync::Sync;

/// Where the schedule's day is, under the desktop API.
const SCHEDULE: &str = "/api/desktop/schedule";

/// Where one patient's appointments are, under the patients API.
fn appointments(patient: Uuid) -> String {
    format!("/api/desktop/patients/{patient}/appointments")
}

// The JSON, as DesktopScheduleContract.cs defines it. Times are the server's, in UTC, as strings; what is written on the
// clinic's clock comes written.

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
    pub copy: CopyOf,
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
    pub copy: Option<CopyOf>,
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
    pub copy: CopyOf,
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
    let clinician = clinician.map(|clinician| clinician.to_string());
    let path = with_query(
        SCHEDULE,
        &[("clinician", clinician.as_deref()), ("day", given(day))],
    );
    get(sync, "load the schedule", &path).await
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

    use serde_json::{Value, json};

    use super::*;
    use crate::asking::NOT_CLINICIAN;
    use crate::test_support::{ACCOUNT, FakeServer, clinician, signed_in};

    const PATIENT: &str = "018f0000-0000-7000-8000-0000000000c1";
    const APPOINTMENT: &str = "018f0000-0000-7000-8000-0000000000e1";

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
        json!({ "lengths": [10, 15, 20, 30, 45, 60], "timeLabel": "Time (clinic time)", "reasonMaxLength": 200,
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

    /// This screen's requests go through asking.rs as Role::Clinician: an administrator's session is refused, with
    /// nothing sent.
    #[tokio::test]
    async fn only_a_clinicians_session_is_sent() {
        let server = FakeServer::start(the_api);
        let admin = signed_in(&[&server.url], Some(&["Admin"]));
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
        assert!(server.requests().is_empty(), "nothing sent");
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
}
