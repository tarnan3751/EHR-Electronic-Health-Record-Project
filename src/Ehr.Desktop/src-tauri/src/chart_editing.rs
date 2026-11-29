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

use serde::{Deserialize, Serialize};
use serde_json::Value;
use tauri::{AppHandle, State};
use uuid::Uuid;

use crate::App;
use crate::asking::{self, Failed, Role, asked, flag, with_query};
use crate::sync::Sync;
use crate::sync::request::NO_BODY;

/// The patients API, under which these routes are.
const PATIENTS: &str = "/api/desktop/patients";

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

async fn get(sync: &Sync, doing: &str, path: &str) -> Result<Value, Failed> {
    asking::get(sync, Role::Clinician, doing, &format!("{PATIENTS}{path}")).await
}

async fn post<B: Serialize>(
    sync: &Sync,
    doing: &str,
    path: &str,
    body: Option<&B>,
) -> Result<Value, Failed> {
    asking::post(
        sync,
        Role::Clinician,
        doing,
        &format!("{PATIENTS}{path}"),
        body,
    )
    .await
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

// The commands, run by asking.rs's asked!: the lock checked before the request and once the answer is in, then a
// sign-in the server ended handed to the lock and an update it asked for to the update check.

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
    use serde_json::json;

    use super::*;
    use crate::asking::NOT_CLINICIAN;
    use crate::test_support::{FakeServer, clinician, signed_in};

    const PATIENT: &str = "018f0000-0000-7000-8000-0000000000d1";
    const ENTRY: &str = "018f0000-0000-7000-8000-0000000000e1";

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
        let sync = clinician(&[&server.url]);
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

        assert_eq!(lists(&admin, patient(), false).await.unwrap_err(), refused);
        assert_eq!(
            no_known_allergies(&admin, patient()).await.unwrap_err(),
            refused
        );
        assert!(server.requests().is_empty(), "nothing sent");
    }

    /// A list or a code kind the API doesn't have, and a session that isn't a clinician's, are refused here: nothing
    /// reaches the network. Signed out, the sign-in takes over.
    #[tokio::test]
    async fn what_the_api_would_refuse_is_never_sent() {
        let server = FakeServer::start(the_api);
        let sync = clinician(&[&server.url]);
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
}
