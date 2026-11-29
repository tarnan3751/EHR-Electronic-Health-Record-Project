//! The clinician's inbox and a patient's conversations (frontend/js/inbox/): one command per request of the server's
//! inbox and messages API (src/Ehr.Web/Api/Desktop/DesktopInboxApi.cs, its JSON in DesktopInboxContract.cs, camelCase
//! on the wire), each asked for by the person on a screen, never by the background round (sync.rs). The server decides
//! who may read and send what, and records every read and write; each command checks the lock and that the session is
//! a clinician's before it asks, and again once the answer is in, so that an answer that arrives after the lock or a
//! sign-out gives the page nothing.
//!
//! Nothing of these is stored on this computer: not the inbox, a conversation, nor a message being written. Each screen
//! asks the server whenever it's shown, so there is no offline version: with no server, a screen says it needs one.
//! A write is sent once, through `Sync::post`: one the server didn't confirm is `Unknown`, never sent again, and the
//! screen asks again so the person sees whether it was applied.

use serde::{Deserialize, Serialize};
use tauri::{AppHandle, State};
use uuid::Uuid;

use crate::App;
use crate::asking::{self, Failed, Role, asked};
use crate::sync::Sync;
use crate::sync::request::NO_BODY;

/// Where the inbox and the patients API are, under the desktop API.
const INBOX: &str = "/api/desktop/inbox";
const PATIENTS: &str = "/api/desktop/patients";

// The JSON, as DesktopInboxContract.cs defines it. Times are the server's, in UTC, as strings: the page writes them on
// the clinic's clock.

/// The clinician's inbox, as the web's inbox page lists it for them.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ClinicianInbox {
    pub items: Vec<InboxItem>,
    pub more: bool,
    pub limit: i64,
    pub not_now: Option<String>,
    pub clinic_time_zone: String,
}

/// One item: the patient by name ("Family, Given") and MRN, where it opens, and whether "Mark done" is offered.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct InboxItem {
    pub id: Uuid,
    pub kind: String,
    pub kind_name: String,
    pub summary: String,
    pub created_at: String,
    pub done_at: Option<String>,
    pub patient_id: Option<Uuid>,
    pub patient_name: Option<String>,
    pub patient_mrn: Option<String>,
    pub abnormal: bool,
    pub needs_review: bool,
    pub mark_done: bool,
    pub opens: Option<InboxOpens>,
    pub note: Option<String>,
}

/// Where an item opens: "conversation", "results", "note", "refill" or "form-answers", with the row it opens.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct InboxOpens {
    pub target: String,
    pub patient_id: Uuid,
    pub source: Uuid,
    pub words: String,
    pub fragment: Option<String>,
}

/// The app bar's count: how many items in the account's own inbox still need action, `{ "waiting": n }`, for a
/// clinician or an administrator alike, the number the web's app bar shows.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct InboxCount {
    pub waiting: i64,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
pub struct InboxItemDone {
    pub id: Uuid,
}

/// A patient's latest conversations, as the chart's Messages section lists them.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct PatientConversations {
    pub patient_id: Uuid,
    pub patient_name: String,
    pub patient_mrn: String,
    pub threads: Vec<ConversationListed>,
    pub may_write: bool,
    pub clinic_time_zone: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ConversationListed {
    pub id: Uuid,
    pub subject: String,
    pub last_message_at: String,
    pub new: bool,
}

/// One conversation, as its page shows it, and whether the page offers a reply, or why not.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Conversation {
    pub id: Uuid,
    pub patient_id: Uuid,
    pub patient_name: String,
    pub patient_mrn: String,
    pub subject: String,
    pub messages: Vec<ConversationMessage>,
    pub may_reply: bool,
    pub cannot_reply: Option<String>,
    pub clinic_time_zone: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ConversationMessage {
    pub id: Uuid,
    pub sender: String,
    pub from: String,
    pub body: String,
    pub sent_at: String,
    pub mine: bool,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ConversationSent {
    pub thread_id: Uuid,
}

#[derive(Serialize, Debug)]
struct NewConversation<'a> {
    subject: &'a str,
    body: &'a str,
}

#[derive(Serialize, Debug)]
struct ConversationReply<'a> {
    body: &'a str,
}

// The requests, on the sync client, through asking.rs: each refused without a request for a session that isn't a
// clinician's, and an answer for a session that has changed since gives the page nothing.

async fn get<T: serde::de::DeserializeOwned>(
    sync: &Sync,
    doing: &str,
    path: &str,
) -> Result<T, Failed> {
    asking::get(sync, Role::Clinician, doing, path).await
}

async fn post<B: Serialize, T: serde::de::DeserializeOwned>(
    sync: &Sync,
    doing: &str,
    path: &str,
    body: Option<&B>,
) -> Result<T, Failed> {
    asking::post(sync, Role::Clinician, doing, path, body).await
}

async fn items(sync: &Sync, done: bool) -> Result<ClinicianInbox, Failed> {
    let path = if done {
        format!("{INBOX}?done=true")
    } else {
        INBOX.to_owned()
    };
    get(sync, "load the inbox", &path).await
}

/// The app bar's count, for whichever role the session has (`Role::Staff`): the server answers a clinician's, an
/// administrator's and a both-roles token alike. Asked only when the page asks; nothing here polls.
async fn count(sync: &Sync) -> Result<InboxCount, Failed> {
    asking::get(
        sync,
        Role::Staff,
        "count the inbox",
        &format!("{INBOX}/count"),
    )
    .await
}

async fn mark_done(sync: &Sync, id: Uuid) -> Result<InboxItemDone, Failed> {
    post(sync, "mark it done", &format!("{INBOX}/{id}/done"), NO_BODY).await
}

async fn conversations(sync: &Sync, patient: Uuid) -> Result<PatientConversations, Failed> {
    let path = format!("{PATIENTS}/{patient}/messages");
    get(sync, "load the messages", &path).await
}

async fn conversation(sync: &Sync, patient: Uuid, thread: Uuid) -> Result<Conversation, Failed> {
    let path = format!("{PATIENTS}/{patient}/messages/{thread}");
    get(sync, "load the conversation", &path).await
}

async fn start(
    sync: &Sync,
    patient: Uuid,
    subject: &str,
    body: &str,
) -> Result<ConversationSent, Failed> {
    let path = format!("{PATIENTS}/{patient}/messages");
    let message = NewConversation { subject, body };
    post(sync, "send the message", &path, Some(&message)).await
}

async fn reply(
    sync: &Sync,
    patient: Uuid,
    thread: Uuid,
    body: &str,
) -> Result<ConversationSent, Failed> {
    let path = format!("{PATIENTS}/{patient}/messages/{thread}/reply");
    post(
        sync,
        "send the reply",
        &path,
        Some(&ConversationReply { body }),
    )
    .await
}

// The commands, run by asking.rs's `asked!`: the lock checked before the request and once the answer is in; afterwards
// a sign-in the server ended goes to the lock, and an update the server asked for to the update check.

#[tauri::command]
pub async fn inbox_items(
    app: State<'_, App>,
    handle: AppHandle,
    done: bool,
) -> Result<ClinicianInbox, Failed> {
    asked!(app, handle, |sync| items(sync, done))
}

#[tauri::command]
pub async fn inbox_count(app: State<'_, App>, handle: AppHandle) -> Result<InboxCount, Failed> {
    asked!(app, handle, |sync| count(sync))
}

#[tauri::command]
pub async fn inbox_mark_done(
    app: State<'_, App>,
    handle: AppHandle,
    id: Uuid,
) -> Result<InboxItemDone, Failed> {
    asked!(app, handle, |sync| mark_done(sync, id))
}

#[tauri::command]
pub async fn messages_list(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
) -> Result<PatientConversations, Failed> {
    asked!(app, handle, |sync| conversations(sync, patient))
}

#[tauri::command]
pub async fn messages_thread(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    thread: Uuid,
) -> Result<Conversation, Failed> {
    asked!(app, handle, |sync| conversation(sync, patient, thread))
}

#[tauri::command]
pub async fn messages_start(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    subject: String,
    body: String,
) -> Result<ConversationSent, Failed> {
    asked!(app, handle, |sync| start(sync, patient, &subject, &body))
}

#[tauri::command]
pub async fn messages_reply(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    thread: Uuid,
    body: String,
) -> Result<ConversationSent, Failed> {
    asked!(app, handle, |sync| reply(sync, patient, thread, &body))
}

#[cfg(test)]
mod tests {
    use keyring_core::api::CredentialStoreApi;
    use keyring_core::mock;
    use serde_json::{Value, json};

    use std::collections::BTreeMap;

    use super::*;
    use crate::asking::{NOT_CLINICIAN, NOT_STAFF, SIGNED_OUT, answered};
    use crate::test_support::{FakeServer, HANG_UP, REVOKED_STATUS, nothing_there};

    const ACCOUNT: &str = "018f0000-0000-7000-8000-0000000000a1";
    const PATIENT: &str = "018f0000-0000-7000-8000-0000000000d1";
    const THREAD: &str = "018f0000-0000-7000-8000-0000000000e1";
    const ITEM: &str = "018f0000-0000-7000-8000-0000000000f1";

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

    fn thread() -> Uuid {
        THREAD.parse().unwrap()
    }

    fn item() -> Uuid {
        ITEM.parse().unwrap()
    }

    fn conversation_json() -> Value {
        json!({ "id": THREAD, "patientId": PATIENT, "patientName": "Messaged, Synthetic", "patientMrn": "MRN-1",
            "subject": "Synthetic: a question", "messages": [{ "id": ITEM, "sender": "patient",
                "from": "Synthetic Messaged", "body": "Synthetic: is it on?", "sentAt": "2026-11-28T10:00:00+00:00",
                "mine": false }],
            "mayReply": true, "cannotReply": null, "copy": { "site": "onprem", "watermark": "7" },
            "clinicTimeZone": "UTC" })
    }

    fn the_api(request: &crate::test_support::Request) -> (u16, String) {
        let (method_and_path, _, _) = request;
        let (method, path) = method_and_path.split_once(' ').unwrap();
        let answer = match (method, path) {
            ("GET", "/api/desktop/inbox/count") => json!({ "waiting": 3 }),
            ("GET", path) if path.starts_with(INBOX) => json!({ "items": [{
                "id": ITEM, "kind": "message", "kindName": "Message", "summary": "A patient sent a message",
                "createdAt": "2026-11-28T10:00:00+00:00", "doneAt": null, "patientId": PATIENT,
                "patientName": "Messaged, Synthetic", "patientMrn": "MRN-1", "abnormal": false, "needsReview": false,
                "markDone": true, "opens": { "target": "conversation", "patientId": PATIENT, "source": THREAD,
                    "words": "Open the conversation" }, "note": null }],
                "more": false, "limit": 50, "notNow": null, "copy": { "site": "onprem", "watermark": "7" },
                "clinicTimeZone": "UTC" }),
            ("POST", path) if path.starts_with(INBOX) => json!({ "id": ITEM }),
            ("GET", path) if path.ends_with("/messages") => json!({
                "patientId": PATIENT, "patientName": "Messaged, Synthetic", "patientMrn": "MRN-1",
                "threads": [{ "id": THREAD, "subject": "Synthetic: a question",
                    "lastMessageAt": "2026-11-28T10:00:00+00:00", "new": true }],
                "mayWrite": true, "copy": { "site": "onprem", "watermark": "7" }, "clinicTimeZone": "UTC" }),
            ("GET", _) => conversation_json(),
            _ => json!({ "threadId": THREAD }),
        };
        (200, answer.to_string())
    }

    #[tokio::test]
    async fn each_request_is_the_one_the_api_expects() {
        let server = FakeServer::start(the_api);
        let sync = clinician_session(&[&server.url]);

        let inbox = items(&sync, false).await.unwrap();
        assert_eq!(
            inbox.items[0].patient_name.as_deref(),
            Some("Messaged, Synthetic")
        );
        let opens = inbox.items[0].opens.as_ref().unwrap();
        assert_eq!(
            (opens.target.as_str(), opens.source),
            ("conversation", thread())
        );
        assert_eq!(opens.fragment, None);
        items(&sync, true).await.unwrap();
        assert_eq!(count(&sync).await.unwrap().waiting, 3);
        assert_eq!(mark_done(&sync, item()).await.unwrap().id, item());
        let listed = conversations(&sync, patient()).await.unwrap();
        assert!(listed.may_write && listed.threads[0].new);
        let shown = conversation(&sync, patient(), thread()).await.unwrap();
        assert_eq!(shown.messages[0].from, "Synthetic Messaged");
        assert!(!shown.messages[0].mine);
        let started = start(&sync, patient(), "Synthetic: subject", "Synthetic: body")
            .await
            .unwrap();
        assert_eq!(started.thread_id, thread());
        reply(&sync, patient(), thread(), "Synthetic: a reply")
            .await
            .unwrap();

        let none = || None;
        let expected = [
            ("GET /api/desktop/inbox".to_owned(), none()),
            ("GET /api/desktop/inbox?done=true".to_owned(), none()),
            ("GET /api/desktop/inbox/count".to_owned(), none()),
            (format!("POST /api/desktop/inbox/{ITEM}/done"), none()),
            (
                format!("GET /api/desktop/patients/{PATIENT}/messages"),
                none(),
            ),
            (
                format!("GET /api/desktop/patients/{PATIENT}/messages/{THREAD}"),
                none(),
            ),
            (
                format!("POST /api/desktop/patients/{PATIENT}/messages"),
                Some(json!({ "subject": "Synthetic: subject", "body": "Synthetic: body" })),
            ),
            (
                format!("POST /api/desktop/patients/{PATIENT}/messages/{THREAD}/reply"),
                Some(json!({ "body": "Synthetic: a reply" })),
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

    /// The app bar's count is asked for a clinician-only, an administrator-only and a both-roles session alike, the
    /// one route each time with the session's token; a session with neither role is refused here and signed out the
    /// sign-in takes over, without a request.
    #[tokio::test]
    async fn the_count_is_asked_for_either_role() {
        let server = FakeServer::start(the_api);
        for roles in [&["Clinician"][..], &["Admin"], &["Admin", "Clinician"]] {
            let sync = signed_in(&[&server.url], Some(roles));
            assert_eq!(count(&sync).await.unwrap(), InboxCount { waiting: 3 });
            assert_eq!(
                serde_json::to_value(count(&sync).await.unwrap()).unwrap(),
                json!({ "waiting": 3 })
            );
        }
        let requests = server.requests();
        assert_eq!(requests.len(), 6);
        for request in &requests {
            assert_eq!(request.0, "GET /api/desktop/inbox/count");
            assert_eq!(request.1.as_deref(), Some("Bearer the-token"));
            assert!(request.2.is_empty());
        }

        let neither = FakeServer::start(the_api);
        assert_eq!(
            count(&signed_in(&[&neither.url], Some(&["Patient"])))
                .await
                .unwrap_err(),
            Failed::Refused {
                words: NOT_STAFF.to_owned(),
                fields: BTreeMap::new(),
            }
        );
        assert_eq!(
            count(&signed_in(&[&neither.url], None)).await.unwrap_err(),
            Failed::Stopped {
                words: "Sign in to count the inbox.".to_owned()
            }
        );
        assert!(neither.requests().is_empty(), "nothing sent");
    }

    /// A session that isn't a clinician's is refused here, an administrator's included, and signed out the sign-in
    /// takes over: nothing reaches the network. An account with both roles is a clinician's.
    #[tokio::test]
    async fn only_a_clinicians_session_is_sent() {
        let server = FakeServer::start(the_api);
        let admin = signed_in(&[&server.url], Some(&["Admin"]));
        let nobody = signed_in(&[&server.url], None);
        let refused = Failed::Refused {
            words: NOT_CLINICIAN.to_owned(),
            fields: BTreeMap::new(),
        };

        assert_eq!(items(&admin, false).await.unwrap_err(), refused);
        assert_eq!(mark_done(&admin, item()).await.unwrap_err(), refused);
        assert_eq!(conversations(&admin, patient()).await.unwrap_err(), refused);
        assert_eq!(
            reply(&admin, patient(), thread(), "Synthetic")
                .await
                .unwrap_err(),
            refused
        );
        assert_eq!(
            items(&nobody, false).await.unwrap_err(),
            Failed::Stopped {
                words: "Sign in to load the inbox.".to_owned()
            }
        );
        assert!(server.requests().is_empty(), "nothing sent");

        let both = signed_in(&[&server.url], Some(&["Admin", "Clinician"]));
        assert_eq!(items(&both, false).await.unwrap().items.len(), 1);
    }

    /// Each failure kind reaches the page as its own kind: no server, an unconfirmed write, a refusal in the server's
    /// words with a form's field messages by field, the chart's refusal, the sign-in's end, and anything else.
    #[tokio::test]
    async fn each_failure_reaches_the_page_as_its_kind() {
        let address = nothing_there();
        let Failed::Unreachable { words } = items(&clinician_session(&[&address]), false)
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
        let sync = clinician_session(&[&not_saved.url]);
        for write in [
            reply(&sync, patient(), thread(), "Synthetic")
                .await
                .map(|_| ()),
            mark_done(&sync, item()).await.map(|_| ()),
        ] {
            assert_eq!(
                write.unwrap_err(),
                Failed::Unknown {
                    words: "Not saved. The clinic's server can't be reached.".to_owned()
                }
            );
        }

        let refuses = FakeServer::start(|request| {
            if request.0.starts_with("POST") && request.0.ends_with("/messages") {
                (
                    400,
                    json!({ "title": "One or more validation errors occurred.", "status": 400,
                        "errors": { "subject": ["Enter a subject."], "body": ["Write your message."] } })
                    .to_string(),
                )
            } else if request.0.ends_with("/reply") {
                (
                    403,
                    json!({ "problem": "To reply, add this patient to My patients." }).to_string(),
                )
            } else if request.0.ends_with("/done") {
                (
                    409,
                    json!({ "problem": "Nothing to mark. That item may already be done." })
                        .to_string(),
                )
            } else if request.0.ends_with("/messages") {
                (
                    403,
                    json!({ "problem": "Not one of your patients. Breaking the glass needs the clinic's server.",
                        "code": "not-on-panel", "copy": { "site": "cloud", "watermark": "3" } })
                    .to_string(),
                )
            } else {
                (429, "{}".to_owned())
            }
        });
        let sync = clinician_session(&[&refuses.url]);
        assert_eq!(
            start(&sync, patient(), " ", "").await.unwrap_err(),
            Failed::Refused {
                words: "Write your message. Enter a subject.".to_owned(),
                fields: BTreeMap::from([
                    ("body".to_owned(), vec!["Write your message.".to_owned()]),
                    ("subject".to_owned(), vec!["Enter a subject.".to_owned()]),
                ]),
            }
        );
        assert_eq!(
            reply(&sync, patient(), thread(), "Synthetic")
                .await
                .unwrap_err(),
            Failed::Refused {
                words: "To reply, add this patient to My patients.".to_owned(),
                fields: BTreeMap::new(),
            }
        );
        assert_eq!(
            mark_done(&sync, item()).await.unwrap_err(),
            Failed::Refused {
                words: "Nothing to mark. That item may already be done.".to_owned(),
                fields: BTreeMap::new(),
            }
        );
        assert_eq!(
            conversations(&sync, patient()).await.unwrap_err(),
            Failed::Refused {
                words: "Not one of your patients. Breaking the glass needs the clinic's server."
                    .to_owned(),
                fields: BTreeMap::new(),
            }
        );
        assert_eq!(
            items(&sync, false).await.unwrap_err(),
            Failed::Problem {
                words: "Couldn't load the inbox. The server answered 429 Too Many Requests."
                    .to_owned()
            }
        );

        let revoked = FakeServer::start(|_| (REVOKED_STATUS, "{}".to_owned()));
        let sync = clinician_session(&[&revoked.url]);
        assert!(matches!(
            conversation(&sync, patient(), thread()).await.unwrap_err(),
            Failed::Stopped { .. }
        ));
        assert_eq!(
            sync.take_ending(),
            Some(crate::sync::Ending::Revoked),
            "handed on"
        );
    }

    /// An answer that arrives after the window locked, or after the clinician signed out, gives the page nothing, for a
    /// read and for a write alike (the write was made: there is only nothing to draw). Answered while nothing changed,
    /// it does.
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
                    let (sent, ()) = tokio::join!(
                        answered(&app, |sync| reply(sync, patient(), thread(), "Synthetic")),
                        meanwhile_happens
                    );
                    sent.map(|sent| sent.thread_id.to_string())
                } else {
                    let (shown, ()) = tokio::join!(
                        answered(&app, |sync| conversation(sync, patient(), thread())),
                        meanwhile_happens
                    );
                    shown.map(|shown| shown.subject)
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
            let sync = clinician_session(&[&first.url, &next.url]);

            for write in [
                mark_done(&sync, item()).await.map(|_| ()),
                start(&sync, patient(), "Synthetic: s", "Synthetic: b")
                    .await
                    .map(|_| ()),
                reply(&sync, patient(), thread(), "Synthetic: b")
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
