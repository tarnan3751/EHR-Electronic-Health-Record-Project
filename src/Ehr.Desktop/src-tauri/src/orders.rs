//! The clinician's orders, results and refill requests (frontend/js/orders/): one command per request of the server's
//! orders API (src/Ehr.Web/Api/Desktop/DesktopOrdersApi.cs, its JSON in DesktopOrdersContract.cs, camelCase on the
//! wire), each asked for by the person on a screen, never by the background round (sync.rs). The server decides
//! everything: who may open the chart and order, every check of an order, the duplicates and safety warnings and their
//! words, the results' flags and ranges, and what is recorded. The commands only check the lock and that the session is
//! a clinician's, before they ask and again when the answer arrives (asking.rs).
//!
//! Nothing of this is stored on this computer: each screen asks the server whenever it's shown, so with no server a
//! screen says it needs one. A write is sent once (Sync::post) and never again from here; when it isn't confirmed, the
//! screen reloads so the person sees whether it was applied. The answers go to the page as the server gave them.

use std::collections::BTreeMap;

use serde::Serialize;
use serde_json::Value;
use tauri::{AppHandle, State};
use uuid::Uuid;

use crate::App;
use crate::asking::{self, Failed, Role, asked, given, with_query};
use crate::sync::Sync;

/// Where a patient's routes are, under the desktop API.
fn patient_path(patient: Uuid, rest: &str) -> String {
    format!("/api/desktop/patients/{patient}{rest}")
}

/// "Sign order", as the order form sends it (OrderRequest).
#[derive(Serialize, serde::Deserialize, Debug, Default, PartialEq)]
#[serde(rename_all = "camelCase", default)]
pub struct OrderRequest {
    #[serde(rename = "type")]
    pub kind: Option<String>,
    pub item: Option<String>,
    pub details: BTreeMap<String, String>,
    pub duplicate_reason: Option<String>,
    pub safety_reason: Option<String>,
    pub safety_seen: bool,
    pub change_reason: Option<String>,
    pub replaces: Option<Uuid>,
    pub refill: Option<Uuid>,
    pub proposal: Option<Uuid>,
}

/// What the order form is asked for: the type chosen, the item typed (for its duplicates and warnings), and the order a
/// change replaces, the refill request it approves or the dictation's proposal it was opened from.
#[derive(serde::Deserialize, Debug, Default)]
#[serde(rename_all = "camelCase", default)]
pub struct FormQuery {
    pub kind: Option<String>,
    pub item: Option<String>,
    pub replaces: Option<Uuid>,
    pub refill: Option<Uuid>,
    pub proposal: Option<Uuid>,
}

#[derive(Serialize)]
struct Reason<'a> {
    reason: &'a str,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct FileResults<'a> {
    values: &'a BTreeMap<String, String>,
    collected_at: &'a str,
}

#[derive(Serialize)]
struct Seen<'a> {
    seen: &'a str,
}

#[derive(Serialize)]
struct Message<'a> {
    message: &'a str,
}

// The requests, on the sync client: each refused without a request for a session that isn't a clinician's, and
// answered only to the session that asked (asking.rs).

async fn get(sync: &Sync, doing: &str, path: &str) -> Result<Value, Failed> {
    asking::get(sync, Role::Clinician, doing, path).await
}

/// A write: sent at most once (Sync::post), and never again from here.
async fn post<B: Serialize>(
    sync: &Sync,
    doing: &str,
    path: &str,
    body: &B,
) -> Result<Value, Failed> {
    asking::post(sync, Role::Clinician, doing, path, Some(body)).await
}

async fn list(sync: &Sync, patient: Uuid) -> Result<Value, Failed> {
    get(sync, "load the orders", &patient_path(patient, "/orders")).await
}

async fn discontinued(sync: &Sync, patient: Uuid) -> Result<Value, Failed> {
    let path = patient_path(patient, "/orders/discontinued");
    get(sync, "load the discontinued orders", &path).await
}

async fn form(sync: &Sync, patient: Uuid, query: &FormQuery) -> Result<Value, Failed> {
    let replaces = query.replaces.map(|id| id.to_string());
    let refill = query.refill.map(|id| id.to_string());
    let proposal = query.proposal.map(|id| id.to_string());
    let path = with_query(
        &patient_path(patient, "/orders/form"),
        &[
            ("type", given(query.kind.as_deref())),
            ("item", given(query.item.as_deref())),
            ("replaces", replaces.as_deref()),
            ("refill", refill.as_deref()),
            ("proposal", proposal.as_deref()),
        ],
    );
    get(sync, "load the order form", &path).await
}

async fn catalog(sync: &Sync, patient: Uuid, kind: &str, typed: &str) -> Result<Value, Failed> {
    let path = with_query(
        &patient_path(patient, "/orders/catalog"),
        &[("type", given(Some(kind))), ("q", given(Some(typed)))],
    );
    get(sync, "find items", &path).await
}

async fn sign(sync: &Sync, patient: Uuid, order: &OrderRequest) -> Result<Value, Failed> {
    post(
        sync,
        "sign the order",
        &patient_path(patient, "/orders"),
        order,
    )
    .await
}

async fn discontinue(
    sync: &Sync,
    patient: Uuid,
    order: Uuid,
    reason: &str,
) -> Result<Value, Failed> {
    let path = patient_path(patient, &format!("/orders/{order}/discontinue"));
    post(sync, "discontinue the order", &path, &Reason { reason }).await
}

async fn results(sync: &Sync, patient: Uuid, order: Uuid) -> Result<Value, Failed> {
    let path = patient_path(patient, &format!("/orders/{order}/results"));
    get(sync, "load the results", &path).await
}

async fn file_results(
    sync: &Sync,
    patient: Uuid,
    order: Uuid,
    values: &BTreeMap<String, String>,
    collected_at: &str,
) -> Result<Value, Failed> {
    let path = patient_path(patient, &format!("/orders/{order}/results"));
    let body = FileResults {
        values,
        collected_at,
    };
    post(sync, "file the results", &path, &body).await
}

async fn acknowledge(sync: &Sync, patient: Uuid, order: Uuid, seen: &str) -> Result<Value, Failed> {
    let path = patient_path(patient, &format!("/orders/{order}/results/acknowledge"));
    post(sync, "acknowledge the results", &path, &Seen { seen }).await
}

async fn refill(sync: &Sync, patient: Uuid, request: Uuid) -> Result<Value, Failed> {
    let path = patient_path(patient, &format!("/refills/{request}"));
    get(sync, "load the refill request", &path).await
}

async fn decline(
    sync: &Sync,
    patient: Uuid,
    request: Uuid,
    message: &str,
) -> Result<Value, Failed> {
    let path = patient_path(patient, &format!("/refills/{request}/decline"));
    post(sync, "decline the request", &path, &Message { message }).await
}

// The commands. Each checks the lock before its request and again when the answer arrives, and afterwards hands a
// sign-in the server ended to the lock, and an update the server asked for to the update check (asking.rs).

#[tauri::command]
pub async fn orders_list(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| list(sync, patient))
}

#[tauri::command]
pub async fn orders_discontinued(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| discontinued(sync, patient))
}

#[tauri::command]
pub async fn orders_form(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    query: FormQuery,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| form(sync, patient, &query))
}

#[tauri::command]
pub async fn orders_catalog(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    kind: String,
    typed: String,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| catalog(sync, patient, &kind, &typed))
}

#[tauri::command]
pub async fn orders_sign(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    order: OrderRequest,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| sign(sync, patient, &order))
}

#[tauri::command]
pub async fn orders_discontinue(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    order: Uuid,
    reason: String,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| discontinue(
        sync, patient, order, &reason
    ))
}

#[tauri::command]
pub async fn orders_results(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    order: Uuid,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| results(sync, patient, order))
}

#[tauri::command]
pub async fn orders_file_results(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    order: Uuid,
    values: BTreeMap<String, String>,
    collected_at: String,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| file_results(
        sync,
        patient,
        order,
        &values,
        &collected_at
    ))
}

#[tauri::command]
pub async fn orders_acknowledge(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    order: Uuid,
    seen: String,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| acknowledge(sync, patient, order, &seen))
}

#[tauri::command]
pub async fn orders_refill(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    request: Uuid,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| refill(sync, patient, request))
}

#[tauri::command]
pub async fn orders_decline(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    request: Uuid,
    message: String,
) -> Result<Value, Failed> {
    asked!(app, handle, |sync| decline(
        sync, patient, request, &message
    ))
}

#[cfg(test)]
mod tests {
    use std::collections::BTreeMap;

    use serde_json::{Value, json};

    use super::*;
    use crate::asking::NOT_CLINICIAN;
    use crate::test_support::{FakeServer, clinician, signed_in};

    const PATIENT: &str = "018f0000-0000-7000-8000-0000000000d1";
    const ORDER: &str = "018f0000-0000-7000-8000-0000000000e1";
    const REQUEST: &str = "018f0000-0000-7000-8000-0000000000f1";

    fn ids() -> (Uuid, Uuid, Uuid) {
        (
            PATIENT.parse().unwrap(),
            ORDER.parse().unwrap(),
            REQUEST.parse().unwrap(),
        )
    }

    fn order() -> OrderRequest {
        OrderRequest {
            kind: Some("medication".to_owned()),
            item: Some("Lisinopril 10 mg tablet".to_owned()),
            details: BTreeMap::from([("dose".to_owned(), "10 mg".to_owned())]),
            safety_seen: true,
            refill: Some(REQUEST.parse().unwrap()),
            ..OrderRequest::default()
        }
    }

    /// Each request goes with the method, path, query and body the API expects (DesktopOrdersApi.MapDesktopOrders), with
    /// the session's token, and the API's answer reaches the page as it was given.
    #[tokio::test]
    async fn each_request_is_the_one_the_api_expects() {
        let server = FakeServer::start(|request| (200, json!({ "asked": request.0 }).to_string()));
        let sync = clinician(&[&server.url]);
        let (patient, order_id, request) = ids();
        let values = BTreeMap::from([("718-7".to_owned(), "10".to_owned())]);

        let listed = list(&sync, patient).await.unwrap();
        assert_eq!(
            listed,
            json!({ "asked": format!("GET /api/desktop/patients/{PATIENT}/orders") })
        );
        discontinued(&sync, patient).await.unwrap();
        let lab = FormQuery {
            kind: Some("lab".to_owned()),
            ..FormQuery::default()
        };
        form(&sync, patient, &lab).await.unwrap();
        let everything = FormQuery {
            kind: Some("medication".to_owned()),
            item: Some("Amoxicillin 500 mg & co".to_owned()),
            replaces: Some(order_id),
            refill: Some(request),
            proposal: None,
        };
        form(&sync, patient, &everything).await.unwrap();
        let proposed = FormQuery {
            item: Some("  ".to_owned()),
            proposal: Some(request),
            ..FormQuery::default()
        };
        form(&sync, patient, &proposed).await.unwrap();
        catalog(&sync, patient, "lab", "complete blood")
            .await
            .unwrap();
        sign(&sync, patient, &order()).await.unwrap();
        discontinue(&sync, patient, order_id, "Synthetic: no longer needed")
            .await
            .unwrap();
        results(&sync, patient, order_id).await.unwrap();
        file_results(&sync, patient, order_id, &values, "2026-11-29T09:30")
            .await
            .unwrap();
        acknowledge(&sync, patient, order_id, "2-638")
            .await
            .unwrap();
        refill(&sync, patient, request).await.unwrap();
        decline(&sync, patient, request, "Synthetic: please book a visit.")
            .await
            .unwrap();

        let base = format!("/api/desktop/patients/{PATIENT}");
        let expected: Vec<(String, Option<Value>)> = vec![
            (format!("GET {base}/orders"), None),
            (format!("GET {base}/orders/discontinued"), None),
            (format!("GET {base}/orders/form?type=lab"), None),
            (
                format!(
                    "GET {base}/orders/form?type=medication&item=Amoxicillin+500+mg+%26+co&replaces={ORDER}&refill={REQUEST}"
                ),
                None,
            ),
            (format!("GET {base}/orders/form?proposal={REQUEST}"), None),
            (
                format!("GET {base}/orders/catalog?type=lab&q=complete+blood"),
                None,
            ),
            (
                format!("POST {base}/orders"),
                Some(
                    json!({ "type": "medication", "item": "Lisinopril 10 mg tablet", "details": { "dose": "10 mg" },
                    "duplicateReason": null, "safetyReason": null, "safetySeen": true, "changeReason": null,
                    "replaces": null, "refill": REQUEST, "proposal": null }),
                ),
            ),
            (
                format!("POST {base}/orders/{ORDER}/discontinue"),
                Some(json!({ "reason": "Synthetic: no longer needed" })),
            ),
            (format!("GET {base}/orders/{ORDER}/results"), None),
            (
                format!("POST {base}/orders/{ORDER}/results"),
                Some(json!({ "values": { "718-7": "10" }, "collectedAt": "2026-11-29T09:30" })),
            ),
            (
                format!("POST {base}/orders/{ORDER}/results/acknowledge"),
                Some(json!({ "seen": "2-638" })),
            ),
            (format!("GET {base}/refills/{REQUEST}"), None),
            (
                format!("POST {base}/refills/{REQUEST}/decline"),
                Some(json!({ "message": "Synthetic: please book a visit." })),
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

    /// The page's order, as the command receives it from JavaScript, is the body sent.
    #[test]
    fn the_pages_order_is_read_as_sent() {
        let from_page: OrderRequest =
            serde_json::from_value(json!({ "type": "lab", "item": "Complete blood count (CBC)",
            "details": { "indication": "Synthetic fatigue" }, "replaces": ORDER }))
            .unwrap();
        assert_eq!(from_page.kind.as_deref(), Some("lab"));
        assert_eq!(from_page.replaces, Some(ORDER.parse().unwrap()));
        assert!(!from_page.safety_seen && from_page.refill.is_none());
    }

    /// This screen's requests go through asking.rs as Role::Clinician: an administrator's session is refused, with
    /// nothing sent.
    #[tokio::test]
    async fn only_a_clinicians_session_is_sent() {
        let server = FakeServer::start(|_| (200, "{}".to_owned()));
        let admin = signed_in(&[&server.url], Some(&["Admin"]));
        let (patient, order_id, request) = ids();
        let refused = Failed::Refused {
            words: NOT_CLINICIAN.to_owned(),
            fields: BTreeMap::new(),
        };

        assert_eq!(list(&admin, patient).await.unwrap_err(), refused);
        assert_eq!(sign(&admin, patient, &order()).await.unwrap_err(), refused);
        assert_eq!(
            discontinue(&admin, patient, order_id, "Why")
                .await
                .unwrap_err(),
            refused
        );
        assert_eq!(
            decline(&admin, patient, request, "Why").await.unwrap_err(),
            refused
        );
        assert!(server.requests().is_empty(), "nothing sent");
    }
}
