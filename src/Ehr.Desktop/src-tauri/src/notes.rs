//! The notes screens' requests (frontend/js/notes/): one command per request of the server's notes API
//! (src/Ehr.Web/Api/Desktop/DesktopNotesApi.cs, its JSON in DesktopNotesContract.cs, camelCase on the wire), each asked
//! for by the clinician on a screen, never by the background round (sync.rs). The server decides what the clinician may
//! do, with the web's rules, and records it; each command checks the lock and that the session is a clinician's before
//! it asks, and again when the answer arrives (asking.rs), only so that the page gets a clean answer.
//!
//! Nothing of these screens is stored on this computer: not the list of notes, a signed note, its addenda or visit
//! summaries, nor a draft as the server has it. A note is typed in the desktop's own draft editor, whose drafts reach
//! the server through the draft sync (draft_sync.rs); these screens act on the drafts the server already has. With no
//! server, a screen says it needs one.
//!
//! A write is sent at most once (Sync::post) and never again from here: when it isn't confirmed the screen reloads, so
//! the clinician sees whether it was applied.

use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, State};
use uuid::Uuid;

use crate::App;
use crate::asking::{self, Failed, Role, asked};
use crate::sync::Sync;

/// Where a patient's data is, under the desktop API.
const PATIENTS: &str = "/api/desktop/patients";

// The JSON, as DesktopNotesContract.cs defines it. Times are the server's, as strings: the page writes them in the
// clinic's time zone, which each answer names.

/// The copy that answered a read.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct CopyOf {
    pub site: String,
    pub watermark: String,
    #[serde(default)]
    pub position: Option<String>,
}

/// A patient's notes, as the web chart's notes panel lists them.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct NotesAnswer {
    pub drafts: Vec<ListedDraft>,
    pub notes: Vec<ListedNote>,
    pub sensitive_hidden: u32,
    pub sensitive_shown: bool,
    pub on_panel: bool,
    pub copy: CopyOf,
    pub clinic_time_zone: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ListedDraft {
    pub id: Uuid,
    pub version: i64,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ListedNote {
    pub id: Uuid,
    pub signed_at: String,
    pub sensitive: bool,
    pub summary_released: bool,
}

/// A section of a note or draft under the heading it was written with.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Section {
    pub title: String,
    pub text: String,
}

/// A change to something's sensitivity since it was signed or released: the words, when, and the reason.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct SensitivityChange {
    pub words: String,
    pub at: String,
    pub reason: String,
}

/// A signed note as its page shows it, with its addenda and visit summaries and what the page offers.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct NoteAnswer {
    pub note: SignedNote,
    pub addenda: Addenda,
    pub summaries: Summaries,
    pub sources_sensitive: bool,
    pub on_panel: bool,
    pub can_write: bool,
    pub waiting_proposals: u32,
    pub copy: CopyOf,
    pub clinic_time_zone: String,
    /// The review of the first proposal still waiting ("Review it").
    #[serde(default)]
    pub waiting_review_id: Option<Uuid>,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct SignedNote {
    pub id: Uuid,
    pub draft_id: Uuid,
    pub signed_at: String,
    pub signer: String,
    pub sensitive: bool,
    pub sections: Vec<Section>,
    pub sensitivity_change: Option<SensitivityChange>,
    pub may_unmark: bool,
    pub is_signer: bool,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Addenda {
    pub shown: Vec<Addendum>,
    pub sensitive_hidden: u32,
    pub sensitive_shown: bool,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Addendum {
    pub id: Uuid,
    pub text: String,
    pub signed_at: String,
    pub author: String,
    pub by_note_author: bool,
    pub sensitive: bool,
    pub sensitive_inherited: bool,
    pub sensitivity_change: Option<SensitivityChange>,
    pub may_unmark: bool,
    pub can_change_sensitivity: bool,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Summaries {
    pub shown: Vec<Summary>,
    pub sensitive_hidden: u32,
    pub sensitive_shown: bool,
    pub has_standing: bool,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Summary {
    pub id: Uuid,
    pub talked_about: String,
    pub found: String,
    pub next_steps: String,
    pub released_by: String,
    pub released_at: String,
    pub sensitive: bool,
    pub sensitive_inherited: bool,
    pub sensitivity_change: Option<SensitivityChange>,
    pub withdrawn_at: Option<String>,
    pub withdrawn_by: Option<String>,
    pub withdrawn_reason: Option<String>,
    pub may_unmark: bool,
    pub can_change_sensitivity: bool,
}

/// A draft as the Confirm signature and Discard draft pages show it.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DraftAnswer {
    pub id: Uuid,
    pub version: i64,
    pub sections: Vec<Section>,
    pub signing_problems: Vec<String>,
    pub discard_problems: Vec<String>,
    pub open_dictation: bool,
    pub discard_at_the_clinic: bool,
    pub can_write: bool,
    pub copy: CopyOf,
    pub clinic_time_zone: String,
}

/// The note just signed.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DraftSigned {
    pub note_id: Uuid,
}

/// What the note's page says once a change is done, and whether to show sensitive items when it is shown again.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct NoteChanged {
    pub done: String,
    pub show_sensitive: bool,
}

/// A draft as the note editor opens it (the Edit page).
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct EditorAnswer {
    pub id: Uuid,
    pub version: i64,
    pub subjective: String,
    pub objective: String,
    pub assessment: String,
    pub plan: String,
    pub origin: String,
    pub note_template_code: Option<String>,
    pub visit_types: Vec<VisitType>,
    pub definitions: std::collections::BTreeMap<String, String>,
    pub saved: Vec<Section>,
    pub dictation_waiting: bool,
    pub waiting_proposals: u32,
    pub can_write: bool,
    pub copy: CopyOf,
    pub clinic_time_zone: String,
    /// The dictation waiting on it, to resume its review.
    #[serde(default)]
    pub active_review_id: Option<Uuid>,
    /// Listening to a visit is offered: switched on, set up, and at the clinic.
    #[serde(default)]
    pub can_listen: bool,
}

/// A visit type with its prompts for the four sections, as the page shows them.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct VisitType {
    pub code: String,
    pub title: String,
    pub subjective: String,
    pub objective: String,
    pub assessment: String,
    pub plan: String,
}

/// "New note": the new draft.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DraftStarted {
    pub id: Uuid,
    pub version: i64,
}

/// Saved, at `version`; for "Sign note…", what holds the signature.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DraftSaved {
    pub version: i64,
    pub problems: Vec<String>,
}

/// The latest day's vital signs for Objective.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct VitalsOffer {
    pub text: Option<String>,
    pub day: Option<String>,
    pub today: bool,
}

/// What the editor saves: the four sections and the visit type.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Written {
    pub subjective: String,
    pub objective: String,
    pub assessment: String,
    pub plan: String,
    pub note_template_code: Option<String>,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct SaveDraft<'a> {
    version: i64,
    #[serde(flatten)]
    written: &'a Written,
    review: bool,
}

/// A dictation's review, as the Review page shows it. Passed to the page as it came: the screen draws it.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ReviewAnswer {
    pub id: Uuid,
    pub draft_id: Uuid,
    pub version: i64,
    pub state: String,
    pub ambient: bool,
    pub signed: bool,
    pub translated: bool,
    pub transcript_kept: bool,
    pub decide_at_the_clinic: bool,
    pub transcript_gone: bool,
    pub transcript: Option<String>,
    pub transcript_note: Option<String>,
    pub created_at: String,
    pub fields: Vec<ReviewField>,
    pub chart_proposals: Vec<ReviewChartProposal>,
    pub saved: Vec<Section>,
    pub can_write: bool,
    pub copy: Option<CopyOf>,
    pub clinic_time_zone: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ReviewField {
    pub field: String,
    pub label: String,
    pub proposal_id: Option<Uuid>,
    pub state: Option<String>,
    pub state_words: String,
    pub original_value: Option<String>,
    pub approved_value: Option<String>,
    pub statements: Vec<TranslatedSentence>,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct TranslatedSentence {
    pub english: String,
    pub spanish: String,
}

#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ReviewChartProposal {
    pub id: Uuid,
    pub is_order: bool,
    pub kind_words: String,
    pub state_words: String,
    pub waiting: bool,
    pub before: String,
    pub words: String,
    pub after: String,
    pub heard_after: String,
    pub warnings: Vec<String>,
    pub decided_at: Option<String>,
    pub order_id: Option<Uuid>,
    pub allergy_id: Option<Uuid>,
}

/// A review change done: finished (the note goes on in the editor), or the review as it now stands.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ReviewChanged {
    pub finished: bool,
    pub review: Option<ReviewAnswer>,
}

/// A decision on one proposed field, its key made by the screen so a retry is the same decision.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Decision {
    pub proposal_id: Uuid,
    pub decision_key: Uuid,
    pub decision: String,
    pub edited_value: Option<String>,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct DecideBody<'a> {
    version: i64,
    #[serde(flatten)]
    decision: &'a Decision,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct FinishBody {
    version: i64,
    append: bool,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct SignDraft {
    version: i64,
    confirmed: bool,
    sensitive: bool,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct DiscardDraft {
    version: i64,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct NewAddendum<'a> {
    text: &'a str,
    sensitive: bool,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct ChangeSensitivity<'a> {
    mark: bool,
    reason: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    addendum: Option<Uuid>,
    #[serde(skip_serializing_if = "Option::is_none")]
    summary: Option<Uuid>,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct NewSummary<'a> {
    talked_about: &'a str,
    found: &'a str,
    next_steps: &'a str,
    sensitive: bool,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct WithdrawSummary<'a> {
    reason: &'a str,
}

// The requests, on the sync client: each refused without a request for a session that isn't a clinician's, and
// answered only to the session that asked (asking.rs).

fn notes_path(patient: Uuid) -> String {
    format!("{PATIENTS}/{patient}/notes")
}

fn with_sensitive(path: String, sensitive: bool) -> String {
    if sensitive {
        format!("{path}?sensitive=true")
    } else {
        path
    }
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

async fn list(sync: &Sync, patient: Uuid, sensitive: bool) -> Result<NotesAnswer, Failed> {
    let path = with_sensitive(notes_path(patient), sensitive);
    get(sync, "load the notes", &path).await
}

async fn note(
    sync: &Sync,
    patient: Uuid,
    note: Uuid,
    sensitive: bool,
) -> Result<NoteAnswer, Failed> {
    let path = with_sensitive(format!("{}/{note}", notes_path(patient)), sensitive);
    get(sync, "load the note", &path).await
}

async fn draft(sync: &Sync, patient: Uuid, draft: Uuid) -> Result<DraftAnswer, Failed> {
    let path = format!("{}/drafts/{draft}", notes_path(patient));
    get(sync, "load the draft", &path).await
}

async fn sign(
    sync: &Sync,
    patient: Uuid,
    draft: Uuid,
    version: i64,
    confirmed: bool,
    sensitive: bool,
) -> Result<DraftSigned, Failed> {
    let path = format!("{}/drafts/{draft}/sign", notes_path(patient));
    let body = SignDraft {
        version,
        confirmed,
        sensitive,
    };
    post(sync, "sign the note", &path, &body).await
}

async fn discard(
    sync: &Sync,
    patient: Uuid,
    draft: Uuid,
    version: i64,
) -> Result<NoteChanged, Failed> {
    let path = format!("{}/drafts/{draft}/discard", notes_path(patient));
    post(sync, "discard the draft", &path, &DiscardDraft { version }).await
}

async fn add_addendum(
    sync: &Sync,
    patient: Uuid,
    note: Uuid,
    text: &str,
    sensitive: bool,
) -> Result<NoteChanged, Failed> {
    let path = format!("{}/{note}/addenda", notes_path(patient));
    let body = NewAddendum { text, sensitive };
    post(sync, "sign the addendum", &path, &body).await
}

async fn change_sensitivity(
    sync: &Sync,
    patient: Uuid,
    note: Uuid,
    mark: bool,
    reason: &str,
    addendum: Option<Uuid>,
    summary: Option<Uuid>,
) -> Result<NoteChanged, Failed> {
    let path = format!("{}/{note}/sensitivity", notes_path(patient));
    let body = ChangeSensitivity {
        mark,
        reason,
        addendum,
        summary,
    };
    post(sync, "change the sensitivity", &path, &body).await
}

async fn release_summary(
    sync: &Sync,
    patient: Uuid,
    note: Uuid,
    summary: (&str, &str, &str),
    sensitive: bool,
) -> Result<NoteChanged, Failed> {
    let path = format!("{}/{note}/summaries", notes_path(patient));
    let (talked_about, found, next_steps) = summary;
    let body = NewSummary {
        talked_about,
        found,
        next_steps,
        sensitive,
    };
    post(sync, "release the visit summary", &path, &body).await
}

async fn withdraw_summary(
    sync: &Sync,
    patient: Uuid,
    note: Uuid,
    summary: Uuid,
    reason: &str,
) -> Result<NoteChanged, Failed> {
    let path = format!(
        "{}/{note}/summaries/{summary}/withdraw",
        notes_path(patient)
    );
    let body = WithdrawSummary { reason };
    post(sync, "withdraw the visit summary", &path, &body).await
}

async fn start(sync: &Sync, patient: Uuid) -> Result<DraftStarted, Failed> {
    let path = format!("{}/drafts", notes_path(patient));
    asking::post(
        sync,
        Role::Clinician,
        "start the note",
        &path,
        crate::sync::request::NO_BODY,
    )
    .await
}

async fn editor(sync: &Sync, patient: Uuid, draft: Uuid) -> Result<EditorAnswer, Failed> {
    let path = format!("{}/drafts/{draft}/edit", notes_path(patient));
    get(sync, "open the draft", &path).await
}

async fn save(
    sync: &Sync,
    patient: Uuid,
    draft: Uuid,
    version: i64,
    written: &Written,
    review: bool,
) -> Result<DraftSaved, Failed> {
    let path = format!("{}/drafts/{draft}/save", notes_path(patient));
    let body = SaveDraft {
        version,
        written,
        review,
    };
    post(sync, "save the draft", &path, &body).await
}

async fn vitals(sync: &Sync, patient: Uuid, draft: Uuid) -> Result<VitalsOffer, Failed> {
    let path = format!("{}/drafts/{draft}/vitals", notes_path(patient));
    get(sync, "load the vital signs", &path).await
}

fn review_path(patient: Uuid, draft: Uuid, review: Uuid) -> String {
    format!("{}/drafts/{draft}/reviews/{review}", notes_path(patient))
}

async fn review(
    sync: &Sync,
    patient: Uuid,
    draft: Uuid,
    review: Uuid,
) -> Result<ReviewAnswer, Failed> {
    get(
        sync,
        "load the review",
        &review_path(patient, draft, review),
    )
    .await
}

async fn decide(
    sync: &Sync,
    (patient, draft, review): (Uuid, Uuid, Uuid),
    version: i64,
    decision: &Decision,
) -> Result<ReviewChanged, Failed> {
    let path = format!("{}/decide", review_path(patient, draft, review));
    let body = DecideBody { version, decision };
    post(sync, "save the decision", &path, &body).await
}

/// "reject-all" or "complete", with the version shown.
async fn finish(
    sync: &Sync,
    (patient, draft, review): (Uuid, Uuid, Uuid),
    how: &str,
    version: i64,
    append: bool,
) -> Result<ReviewChanged, Failed> {
    let path = format!("{}/{how}", review_path(patient, draft, review));
    post(
        sync,
        "finish the review",
        &path,
        &FinishBody { version, append },
    )
    .await
}

async fn discard_review(
    sync: &Sync,
    (patient, draft, review): (Uuid, Uuid, Uuid),
) -> Result<ReviewChanged, Failed> {
    let path = format!("{}/discard", review_path(patient, draft, review));
    asking::post(
        sync,
        Role::Clinician,
        "discard the dictation",
        &path,
        crate::sync::request::NO_BODY,
    )
    .await
}

async fn dismiss(
    sync: &Sync,
    (patient, draft, review): (Uuid, Uuid, Uuid),
    proposal: Uuid,
) -> Result<ReviewChanged, Failed> {
    let path = format!(
        "{}/proposals/{proposal}/dismiss",
        review_path(patient, draft, review)
    );
    asking::post(
        sync,
        Role::Clinician,
        "dismiss the proposal",
        &path,
        crate::sync::request::NO_BODY,
    )
    .await
}

// Dictating into a draft, through the dictation API's routes for the desktop (DictationApi.MapOfflineDictation, under
// /api/desktop/offline-dictation, for a patient on the clinician's panel): the same routes the web's Dictate page uses
// for a note, with the desktop's token.

/// The dictation API's routes for the desktop, for `patient`, with a chunk's number when given.
fn dictation_path(route: &str, patient: Uuid, seq: Option<usize>) -> String {
    let mut path = format!("/api/desktop/offline-dictation/{route}?patient={patient}");
    if let Some(seq) = seq {
        path.push_str(&format!("&seq={seq}"));
    }
    path
}

/// The largest chunk the API takes (DictationApi.MaxChunkBytes).
const MAX_CHUNK_BYTES: usize = 2 * 1024 * 1024;

/// How many times staging is asked again while the service says the result is still being prepared; each ask waits
/// up to 10 seconds for it at the server.
const STAGE_ASKS: usize = 6;

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct ForNote {
    review_id: Uuid,
    patient_id: Uuid,
    draft_id: Uuid,
    version: i64,
    spoken_language: &'static str,
}

/// The dictation bound to its review (DictationReviewApi's BoundSession).
#[derive(Deserialize, Debug)]
#[serde(rename_all = "camelCase")]
struct Bound {
    session_id: String,
    max_chunk_bytes: usize,
    review_id: Uuid,
}

#[derive(Serialize, Debug)]
struct Stage {
    version: i64,
}

/// The review a dictation was staged as, for the review screen.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Dictated {
    pub review_id: Uuid,
}

/// A recording made on this computer, in the web view's own format (`media_type`, never a fixed one: the server
/// normalizes it), dictated into `draft` at `version`: started as a review of that draft, sent in the service's chunk
/// size, stopped, and staged as a review once the service has sorted it. Each request is a write sent once; one that
/// fails leaves the dictation where it got to, which the draft's editor then shows ("Dictation not reviewed").
async fn dictate(
    sync: &Sync,
    (patient, draft): (Uuid, Uuid),
    version: i64,
    media_type: &str,
    audio: &[u8],
) -> Result<Dictated, Failed> {
    if audio.is_empty() || !media_type.starts_with("audio/") {
        return Err(Failed::Problem {
            words: "Not dictated. The recording is empty or isn't audio.".to_owned(),
        });
    }
    let review_id = Uuid::now_v7();
    let start = ForNote {
        review_id,
        patient_id: patient,
        draft_id: draft,
        version,
        spoken_language: "en",
    };
    let bound: Bound = post(
        sync,
        "start the dictation",
        &dictation_path("for-note", patient, None),
        &start,
    )
    .await?;
    let session_ok = (16..=64).contains(&bound.session_id.len())
        && bound
            .session_id
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_');
    if bound.review_id != review_id || !session_ok || bound.max_chunk_bytes == 0 {
        return Err(Failed::Problem {
            words: "The dictation's answer wasn't understood.".to_owned(),
        });
    }
    let session = bound.session_id;
    for (seq, chunk) in audio
        .chunks(bound.max_chunk_bytes.min(MAX_CHUNK_BYTES))
        .enumerate()
    {
        let _: serde_json::Value = asking::post_bytes(
            sync,
            Role::Clinician,
            "send the dictation",
            &dictation_path(&format!("{session}/audio"), patient, Some(seq)),
            media_type,
            chunk,
        )
        .await?;
    }
    let _: serde_json::Value = asking::post(
        sync,
        Role::Clinician,
        "finish the dictation",
        &dictation_path(&format!("{session}/stop"), patient, None),
        crate::sync::request::NO_BODY,
    )
    .await?;
    let stage = dictation_path(&format!("review/{review_id}/stage"), patient, None);
    for ask in 1..=STAGE_ASKS {
        match post::<_, serde_json::Value>(sync, "prepare the review", &stage, &Stage { version })
            .await
        {
            Ok(_) => return Ok(Dictated { review_id }),
            Err(Failed::Refused { words, .. })
                if words.contains("still being prepared") && ask < STAGE_ASKS => {}
            Err(failed) => return Err(failed),
        }
    }
    unreachable!("the last ask returns")
}

// Listening to a visit, through the Listen page's routes for the desktop (DictationApi.MapOfflineDictation, under
// /api/desktop/offline-dictation/ambient, at the clinic only: the server refuses one that didn't come from the clinic's
// network before anything reaches the service). The screen (frontend/js/notes/listen.js) drives the steps.

/// A dictation service's session ID, as the API takes one: 16 to 64 letters, digits, `_` or `-`.
fn valid_session(id: &str) -> bool {
    (16..=64).contains(&id.len())
        && id
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
}

fn not_a_session() -> Failed {
    Failed::Problem {
        words: "The listening session wasn't understood.".to_owned(),
    }
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
struct AmbientStart<'a> {
    review_id: Uuid,
    patient_id: Uuid,
    draft_id: Uuid,
    version: i64,
    speakers: u8,
    given_by: &'a str,
    agreed: bool,
}

/// A visit's listening, bound to its review: its session, its limits and the draft it goes into.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct ListenBound {
    pub session_id: String,
    pub max_seconds: u32,
    pub max_chunk_bytes: usize,
    pub review_id: Uuid,
    pub draft_id: Option<Uuid>,
    pub version: Option<i64>,
    pub state: String,
}

/// The consent, then the listening: a review of its own (an ID made here), into `draft` at `version`.
async fn listen_start(
    sync: &Sync,
    (patient, draft): (Uuid, Uuid),
    version: i64,
    speakers: u8,
    given_by: &str,
    agreed: bool,
) -> Result<ListenBound, Failed> {
    let start = AmbientStart {
        review_id: Uuid::now_v7(),
        patient_id: patient,
        draft_id: draft,
        version,
        speakers,
        given_by,
        agreed,
    };
    let bound: ListenBound = post(
        sync,
        "start listening",
        &dictation_path("ambient/start", patient, None),
        &start,
    )
    .await?;
    if bound.review_id != start.review_id || !valid_session(&bound.session_id) {
        return Err(not_a_session());
    }
    Ok(bound)
}

/// One chunk of the visit, in the web view's own format, numbered from 0.
async fn listen_audio(
    sync: &Sync,
    patient: Uuid,
    session: &str,
    seq: usize,
    media_type: &str,
    audio: &[u8],
) -> Result<serde_json::Value, Failed> {
    if !valid_session(session) || !media_type.starts_with("audio/") || audio.len() > MAX_CHUNK_BYTES
    {
        return Err(not_a_session());
    }
    let path = dictation_path(&format!("ambient/{session}/audio"), patient, Some(seq));
    asking::post_bytes(
        sync,
        Role::Clinician,
        "send the visit",
        &path,
        media_type,
        audio,
    )
    .await
}

#[derive(Serialize, Debug)]
struct Speakers<'a> {
    speakers: &'a std::collections::BTreeMap<String, String>,
}

/// "stop", "result", or "speakers" with who each voice is: the visit's result, passed to the screen as it came.
async fn listen_step(
    sync: &Sync,
    patient: Uuid,
    session: &str,
    step: &str,
    speakers: Option<&std::collections::BTreeMap<String, String>>,
) -> Result<serde_json::Value, Failed> {
    if !valid_session(session) || !["stop", "result", "speakers"].contains(&step) {
        return Err(not_a_session());
    }
    let path = dictation_path(&format!("ambient/{session}/{step}"), patient, None);
    match speakers {
        Some(speakers) if step == "speakers" => {
            post(sync, "name the voices", &path, &Speakers { speakers }).await
        }
        _ => {
            asking::post(
                sync,
                Role::Clinician,
                "fetch the visit",
                &path,
                crate::sync::request::NO_BODY,
            )
            .await
        }
    }
}

/// The visit's draft saved for review (the dictation's stage route), once.
async fn listen_stage(
    sync: &Sync,
    patient: Uuid,
    review: Uuid,
    version: i64,
) -> Result<serde_json::Value, Failed> {
    let path = dictation_path(&format!("review/{review}/stage"), patient, None);
    post(sync, "prepare the review", &path, &Stage { version }).await
}

/// Discarded: the review, then the service's session, at once, as the Listen page discards them.
async fn listen_discard(
    sync: &Sync,
    patient: Uuid,
    session: &str,
    review: Uuid,
) -> Result<(), Failed> {
    if !valid_session(session) {
        return Err(not_a_session());
    }
    let review_path = dictation_path(&format!("review/{review}/discard"), patient, None);
    let discarded: Result<serde_json::Value, Failed> = asking::post(
        sync,
        Role::Clinician,
        "discard the visit",
        &review_path,
        crate::sync::request::NO_BODY,
    )
    .await;
    let path = dictation_path(&format!("ambient/{session}"), patient, None);
    let _: Option<serde_json::Value> =
        asking::delete(sync, Role::Clinician, "discard the visit", &path).await?;
    discarded.map(|_| ())
}

// The commands, one per request, each through `asked!` (asking.rs): the lock checked before and after, the answer only
// for the session that asked.

#[tauri::command]
pub async fn notes_list(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    sensitive: bool,
) -> Result<NotesAnswer, Failed> {
    asked!(app, handle, |sync| list(sync, patient, sensitive))
}

#[tauri::command]
pub async fn notes_note(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    note_id: Uuid,
    sensitive: bool,
) -> Result<NoteAnswer, Failed> {
    asked!(app, handle, |sync| note(sync, patient, note_id, sensitive))
}

#[tauri::command]
pub async fn notes_draft(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
) -> Result<DraftAnswer, Failed> {
    asked!(app, handle, |sync| draft(sync, patient, draft_id))
}

#[tauri::command]
pub async fn notes_sign(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
    version: i64,
    confirmed: bool,
    sensitive: bool,
) -> Result<DraftSigned, Failed> {
    asked!(app, handle, |sync| sign(
        sync, patient, draft_id, version, confirmed, sensitive
    ))
}

#[tauri::command]
pub async fn notes_discard(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
    version: i64,
) -> Result<NoteChanged, Failed> {
    asked!(app, handle, |sync| discard(
        sync, patient, draft_id, version
    ))
}

#[tauri::command]
pub async fn notes_add_addendum(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    note_id: Uuid,
    text: String,
    sensitive: bool,
) -> Result<NoteChanged, Failed> {
    asked!(app, handle, |sync| add_addendum(
        sync, patient, note_id, &text, sensitive
    ))
}

#[tauri::command]
#[allow(clippy::too_many_arguments)]
pub async fn notes_change_sensitivity(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    note_id: Uuid,
    mark: bool,
    reason: String,
    addendum: Option<Uuid>,
    summary: Option<Uuid>,
) -> Result<NoteChanged, Failed> {
    asked!(app, handle, |sync| change_sensitivity(
        sync, patient, note_id, mark, &reason, addendum, summary
    ))
}

#[tauri::command]
#[allow(clippy::too_many_arguments)]
pub async fn notes_release_summary(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    note_id: Uuid,
    talked_about: String,
    found: String,
    next_steps: String,
    sensitive: bool,
) -> Result<NoteChanged, Failed> {
    asked!(app, handle, |sync| release_summary(
        sync,
        patient,
        note_id,
        (&talked_about, &found, &next_steps),
        sensitive
    ))
}

#[tauri::command]
pub async fn notes_withdraw_summary(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    note_id: Uuid,
    summary_id: Uuid,
    reason: String,
) -> Result<NoteChanged, Failed> {
    asked!(app, handle, |sync| withdraw_summary(
        sync, patient, note_id, summary_id, &reason
    ))
}

#[tauri::command]
pub async fn notes_start(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
) -> Result<DraftStarted, Failed> {
    asked!(app, handle, |sync| start(sync, patient))
}

#[tauri::command]
pub async fn notes_editor(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
) -> Result<EditorAnswer, Failed> {
    asked!(app, handle, |sync| editor(sync, patient, draft_id))
}

#[tauri::command]
pub async fn notes_save(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
    version: i64,
    written: Written,
    review: bool,
) -> Result<DraftSaved, Failed> {
    asked!(app, handle, |sync| save(
        sync, patient, draft_id, version, &written, review
    ))
}

#[tauri::command]
pub async fn notes_vitals(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
) -> Result<VitalsOffer, Failed> {
    asked!(app, handle, |sync| vitals(sync, patient, draft_id))
}

#[tauri::command]
pub async fn notes_review(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
    review_id: Uuid,
) -> Result<ReviewAnswer, Failed> {
    asked!(app, handle, |sync| review(
        sync, patient, draft_id, review_id
    ))
}

#[tauri::command]
#[allow(clippy::too_many_arguments)]
pub async fn notes_decide(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
    review_id: Uuid,
    version: i64,
    decision: Decision,
) -> Result<ReviewChanged, Failed> {
    asked!(app, handle, |sync| decide(
        sync,
        (patient, draft_id, review_id),
        version,
        &decision
    ))
}

/// `how`: "complete" or "reject-all"; anything else is refused here, unsent.
#[tauri::command]
#[allow(clippy::too_many_arguments)]
pub async fn notes_finish_review(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
    review_id: Uuid,
    how: String,
    version: i64,
    append: bool,
) -> Result<ReviewChanged, Failed> {
    if how != "complete" && how != "reject-all" {
        return Err(Failed::Problem {
            words: "Not a way to finish a review.".to_owned(),
        });
    }
    asked!(app, handle, |sync| finish(
        sync,
        (patient, draft_id, review_id),
        &how,
        version,
        append
    ))
}

#[tauri::command]
pub async fn notes_discard_review(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
    review_id: Uuid,
) -> Result<ReviewChanged, Failed> {
    asked!(app, handle, |sync| discard_review(
        sync,
        (patient, draft_id, review_id)
    ))
}

#[tauri::command]
pub async fn notes_dismiss_proposal(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
    review_id: Uuid,
    proposal_id: Uuid,
) -> Result<ReviewChanged, Failed> {
    asked!(app, handle, |sync| dismiss(
        sync,
        (patient, draft_id, review_id),
        proposal_id
    ))
}

#[tauri::command]
#[allow(clippy::too_many_arguments)]
pub async fn notes_dictate(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
    version: i64,
    media_type: String,
    audio: Vec<u8>,
) -> Result<Dictated, Failed> {
    asked!(app, handle, |sync| dictate(
        sync,
        (patient, draft_id),
        version,
        &media_type,
        &audio
    ))
}

#[tauri::command]
#[allow(clippy::too_many_arguments)]
pub async fn notes_listen_start(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    draft_id: Uuid,
    version: i64,
    speakers: u8,
    given_by: String,
    agreed: bool,
) -> Result<ListenBound, Failed> {
    asked!(app, handle, |sync| listen_start(
        sync,
        (patient, draft_id),
        version,
        speakers,
        &given_by,
        agreed
    ))
}

#[tauri::command]
#[allow(clippy::too_many_arguments)]
pub async fn notes_listen_audio(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    session_id: String,
    seq: usize,
    media_type: String,
    audio: Vec<u8>,
) -> Result<serde_json::Value, Failed> {
    asked!(app, handle, |sync| listen_audio(
        sync,
        patient,
        &session_id,
        seq,
        &media_type,
        &audio
    ))
}

#[tauri::command]
pub async fn notes_listen_step(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    session_id: String,
    step: String,
    speakers: Option<std::collections::BTreeMap<String, String>>,
) -> Result<serde_json::Value, Failed> {
    asked!(app, handle, |sync| listen_step(
        sync,
        patient,
        &session_id,
        &step,
        speakers.as_ref()
    ))
}

#[tauri::command]
pub async fn notes_listen_stage(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    review_id: Uuid,
    version: i64,
) -> Result<serde_json::Value, Failed> {
    asked!(app, handle, |sync| listen_stage(
        sync, patient, review_id, version
    ))
}

#[tauri::command]
pub async fn notes_listen_discard(
    app: State<'_, App>,
    handle: AppHandle,
    patient: Uuid,
    session_id: String,
    review_id: Uuid,
) -> Result<(), Failed> {
    asked!(app, handle, |sync| listen_discard(
        sync,
        patient,
        &session_id,
        review_id
    ))
}

#[cfg(test)]
mod tests {
    use std::collections::BTreeMap;

    use keyring_core::api::CredentialStoreApi;
    use keyring_core::mock;
    use serde_json::{Value, json};

    use super::*;
    use crate::asking::NOT_CLINICIAN;
    use crate::test_support::{FakeServer, HANG_UP, REVOKED_STATUS, nothing_there};

    const ACCOUNT: &str = "018f0000-0000-7000-8000-0000000000a1";
    const PATIENT: &str = "018f0000-0000-7000-8000-0000000000d1";
    const NOTE: &str = "018f0000-0000-7000-8000-0000000000e1";
    const DRAFT: &str = "018f0000-0000-7000-8000-0000000000f1";
    const OTHER: &str = "018f0000-0000-7000-8000-0000000000c1";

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

    fn uuid(text: &str) -> Uuid {
        text.parse().unwrap()
    }

    fn copy() -> Value {
        json!({ "site": "on-prem", "watermark": "42", "position": "0/16B3748" })
    }

    fn note_answer() -> Value {
        json!({
            "note": { "id": NOTE, "draftId": DRAFT, "signedAt": "2026-11-28T10:00:00+00:00", "signer": "Dr. Example",
                "sensitive": false, "sections": [{ "title": "Subjective", "text": "Synthetic subjective." }],
                "sensitivityChange": null, "mayUnmark": true, "isSigner": true },
            "addenda": { "shown": [{ "id": OTHER, "text": "Synthetic addendum.", "signedAt": "2026-11-28T11:00:00+00:00",
                "author": "Dr. Other", "byNoteAuthor": false, "sensitive": true, "sensitiveInherited": false,
                "sensitivityChange": { "words": "Marked sensitive by Dr. Other", "at": "2026-11-28T12:00:00+00:00",
                    "reason": "Synthetic reason." }, "mayUnmark": false, "canChangeSensitivity": true }],
                "sensitiveHidden": 0, "sensitiveShown": true },
            "summaries": { "shown": [{ "id": OTHER, "talkedAbout": "Your cough.", "found": "Clear chest.",
                "nextSteps": "Rest.", "releasedBy": "Dr. Example", "releasedAt": "2026-11-28T13:00:00+00:00",
                "sensitive": false, "sensitiveInherited": false, "sensitivityChange": null,
                "withdrawnAt": null, "withdrawnBy": null, "withdrawnReason": null, "mayUnmark": true,
                "canChangeSensitivity": true }], "sensitiveHidden": 0, "sensitiveShown": true, "hasStanding": true },
            "sourcesSensitive": true, "onPanel": true, "canWrite": true, "waitingProposals": 1,
            "copy": copy(), "clinicTimeZone": "America/Chicago"
        })
    }

    /// The API's answer to each request, as DesktopNotesApi gives it.
    fn the_api(request: &crate::test_support::Request) -> (u16, String) {
        let (method_and_path, _, _) = request;
        let path = method_and_path.split_once(' ').unwrap().1;
        let answer = if method_and_path.starts_with("GET") {
            if path.contains("/drafts/") {
                json!({ "id": DRAFT, "version": 2, "sections": [{ "title": "Plan", "text": "Rest." }],
                    "signingProblems": [], "discardProblems": ["Review the proposed orders and allergies first."],
                    "openDictation": true, "discardAtTheClinic": false, "canWrite": true, "copy": copy(),
                    "clinicTimeZone": "UTC" })
            } else if path.contains(&format!("/notes/{NOTE}")) {
                note_answer()
            } else {
                json!({ "drafts": [{ "id": DRAFT, "version": 2 }],
                    "notes": [{ "id": NOTE, "signedAt": "2026-11-28T10:00:00+00:00", "sensitive": false,
                        "summaryReleased": true }],
                    "sensitiveHidden": 1, "sensitiveShown": false, "onPanel": true, "copy": copy(),
                    "clinicTimeZone": "UTC" })
            }
        } else if path.ends_with("/sign") {
            json!({ "noteId": NOTE })
        } else {
            json!({ "done": "Done.", "showSensitive": true })
        };
        (200, answer.to_string())
    }

    /// Each request goes with the method, path and body the API expects (DesktopNotesApi.MapDesktopNotes), with the
    /// session's token, and the API's answer is read.
    #[tokio::test]
    async fn each_request_is_the_one_the_api_expects() {
        let server = FakeServer::start(the_api);
        let sync = clinician(&[&server.url]);
        let (patient, note_id, draft_id, other) =
            (uuid(PATIENT), uuid(NOTE), uuid(DRAFT), uuid(OTHER));

        let listed = list(&sync, patient, false).await.unwrap();
        assert_eq!(
            listed.drafts,
            [ListedDraft {
                id: draft_id,
                version: 2
            }]
        );
        assert!(listed.notes[0].summary_released && listed.sensitive_hidden == 1);
        assert_eq!(listed.copy.position.as_deref(), Some("0/16B3748"));
        list(&sync, patient, true).await.unwrap();
        let shown = note(&sync, patient, note_id, false).await.unwrap();
        assert_eq!(shown.note.signer, "Dr. Example");
        assert_eq!(
            shown.addenda.shown[0]
                .sensitivity_change
                .as_ref()
                .unwrap()
                .words,
            "Marked sensitive by Dr. Other"
        );
        assert!(shown.summaries.has_standing && shown.waiting_proposals == 1);
        note(&sync, patient, note_id, true).await.unwrap();
        let saved = draft(&sync, patient, draft_id).await.unwrap();
        assert_eq!(
            (
                saved.version,
                saved.open_dictation,
                saved.discard_problems.len()
            ),
            (2, true, 1)
        );
        assert_eq!(
            sign(&sync, patient, draft_id, 2, true, false)
                .await
                .unwrap()
                .note_id,
            note_id
        );
        assert_eq!(
            discard(&sync, patient, draft_id, 2).await.unwrap().done,
            "Done."
        );
        add_addendum(&sync, patient, note_id, "Synthetic addendum.", true)
            .await
            .unwrap();
        change_sensitivity(&sync, patient, note_id, true, "A reason.", None, None)
            .await
            .unwrap();
        change_sensitivity(
            &sync,
            patient,
            note_id,
            false,
            "A reason.",
            Some(other),
            None,
        )
        .await
        .unwrap();
        change_sensitivity(
            &sync,
            patient,
            note_id,
            true,
            "A reason.",
            None,
            Some(other),
        )
        .await
        .unwrap();
        let released = release_summary(
            &sync,
            patient,
            note_id,
            ("We talked.", "We found.", "Next."),
            false,
        )
        .await
        .unwrap();
        assert!(released.show_sensitive);
        withdraw_summary(&sync, patient, note_id, other, "Wrong visit.")
            .await
            .unwrap();

        let notes = format!("/api/desktop/patients/{PATIENT}/notes");
        let none = || None;
        let expected = [
            (format!("GET {notes}"), none()),
            (format!("GET {notes}?sensitive=true"), none()),
            (format!("GET {notes}/{NOTE}"), none()),
            (format!("GET {notes}/{NOTE}?sensitive=true"), none()),
            (format!("GET {notes}/drafts/{DRAFT}"), none()),
            (
                format!("POST {notes}/drafts/{DRAFT}/sign"),
                Some(json!({ "version": 2, "confirmed": true, "sensitive": false })),
            ),
            (
                format!("POST {notes}/drafts/{DRAFT}/discard"),
                Some(json!({ "version": 2 })),
            ),
            (
                format!("POST {notes}/{NOTE}/addenda"),
                Some(json!({ "text": "Synthetic addendum.", "sensitive": true })),
            ),
            (
                format!("POST {notes}/{NOTE}/sensitivity"),
                Some(json!({ "mark": true, "reason": "A reason." })),
            ),
            (
                format!("POST {notes}/{NOTE}/sensitivity"),
                Some(json!({ "mark": false, "reason": "A reason.", "addendum": OTHER })),
            ),
            (
                format!("POST {notes}/{NOTE}/sensitivity"),
                Some(json!({ "mark": true, "reason": "A reason.", "summary": OTHER })),
            ),
            (
                format!("POST {notes}/{NOTE}/summaries"),
                Some(
                    json!({ "talkedAbout": "We talked.", "found": "We found.", "nextSteps": "Next.",
                    "sensitive": false }),
                ),
            ),
            (
                format!("POST {notes}/{NOTE}/summaries/{OTHER}/withdraw"),
                Some(json!({ "reason": "Wrong visit." })),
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

    /// The editor's requests: New note, opening a draft, saving it (and "Sign note…") with the version and the four
    /// sections, and the vital signs, each as the API expects, the answers read.
    #[tokio::test]
    async fn the_editors_requests_are_the_ones_the_api_expects() {
        let server = FakeServer::start(|request| {
            let path = request.0.split_once(' ').unwrap().1;
            let answer = if path.ends_with("/edit") {
                json!({ "id": DRAFT, "version": 3, "subjective": "Typed offline.", "objective": "", "assessment": "",
                    "plan": "", "origin": "body", "noteTemplateCode": null,
                    "visitTypes": [{ "code": "acute", "title": "Acute visit", "subjective": "Acute visit: S.",
                        "objective": "Acute visit: O.", "assessment": "Acute visit: A.", "plan": "Acute visit: P." }],
                    "definitions": { "Subjective": "What the patient reports." },
                    "saved": [{ "title": "Draft text", "text": "Typed offline." }], "dictationWaiting": false,
                    "waitingProposals": 0, "canWrite": true, "copy": copy(), "clinicTimeZone": "UTC" })
            } else if path.ends_with("/save") {
                json!({ "version": 4, "problems": ["Objective is required."] })
            } else if path.ends_with("/vitals") {
                json!({ "text": "BP 124/78 mmHg", "day": "Nov 29, 2026", "today": true })
            } else {
                json!({ "id": DRAFT, "version": 1 })
            };
            (200, answer.to_string())
        });
        let sync = clinician(&[&server.url]);
        let (patient, draft_id) = (uuid(PATIENT), uuid(DRAFT));

        assert_eq!(start(&sync, patient).await.unwrap().version, 1);
        let opened = editor(&sync, patient, draft_id).await.unwrap();
        assert_eq!((opened.origin.as_str(), opened.version), ("body", 3));
        assert_eq!(opened.visit_types[0].subjective, "Acute visit: S.");
        let written = Written {
            subjective: "S.".to_owned(),
            objective: "".to_owned(),
            assessment: "A.".to_owned(),
            plan: "P.".to_owned(),
            note_template_code: Some("acute".to_owned()),
        };
        let saved = save(&sync, patient, draft_id, 3, &written, true)
            .await
            .unwrap();
        assert_eq!(saved.problems, ["Objective is required."]);
        assert!(vitals(&sync, patient, draft_id).await.unwrap().today);

        let notes = format!("/api/desktop/patients/{PATIENT}/notes");
        let expected = [
            (format!("POST {notes}/drafts"), None),
            (format!("GET {notes}/drafts/{DRAFT}/edit"), None),
            (
                format!("POST {notes}/drafts/{DRAFT}/save"),
                Some(
                    json!({ "version": 3, "subjective": "S.", "objective": "", "assessment": "A.",
                    "plan": "P.", "noteTemplateCode": "acute", "review": true }),
                ),
            ),
            (format!("GET {notes}/drafts/{DRAFT}/vitals"), None),
        ];
        let requests = server.requests();
        assert_eq!(requests.len(), expected.len());
        for (request, (path, body)) in requests.iter().zip(expected) {
            assert_eq!(request.0, path);
            let sent: Option<Value> =
                (!request.2.is_empty()).then(|| serde_json::from_str(&request.2).unwrap());
            assert_eq!(sent, body, "{path}");
        }

        // A save the server refused for its version, in the page's words; one never confirmed is unknown, sent once.
        let conflict = FakeServer::start(|_| {
            (
                409,
                json!({ "problem": "This draft changed elsewhere. Open the saved draft in another tab and compare before saving again." })
                    .to_string(),
            )
        });
        assert_eq!(
            save(&clinician(&[&conflict.url]), patient, draft_id, 2, &written, false)
                .await
                .unwrap_err(),
            Failed::Refused {
                words: "This draft changed elsewhere. Open the saved draft in another tab and compare before saving again."
                    .to_owned(),
                fields: BTreeMap::new(),
            }
        );
        let lost = FakeServer::start(|_| (HANG_UP, String::new()));
        assert!(matches!(
            save(
                &clinician(&[&lost.url]),
                patient,
                draft_id,
                2,
                &written,
                false
            )
            .await
            .unwrap_err(),
            Failed::Unknown { .. }
        ));
        assert_eq!(lost.requests().len(), 1, "sent once");
    }

    /// The review's requests: reading it, a decision with its key, completing and rejecting everything with the version,
    /// discarding the dictation and dismissing a proposed order or allergy, each as the API expects.
    #[tokio::test]
    async fn the_reviews_requests_are_the_ones_the_api_expects() {
        let answer = json!({ "id": OTHER, "draftId": DRAFT, "version": 5, "state": "pending", "ambient": false,
            "signed": false, "translated": false, "transcriptKept": false, "decideAtTheClinic": false,
            "transcriptGone": false, "transcript": "Synthetic dictation.", "transcriptNote": null,
            "createdAt": "2026-11-29T09:00:00+00:00",
            "fields": [{ "field": "subjective", "label": "Subjective", "proposalId": NOTE, "state": "pending",
                "stateWords": "Awaiting review", "originalValue": "Cough.", "approvedValue": null, "statements": [] }],
            "chartProposals": [{ "id": NOTE, "isOrder": true, "kindWords": "Order", "stateWords": "Awaiting review",
                "waiting": true, "before": "", "words": "Order a chest x-ray.", "after": "", "heardAfter": "",
                "warnings": [], "decidedAt": null, "orderId": null, "allergyId": null }],
            "saved": [], "canWrite": true, "copy": null, "clinicTimeZone": "UTC" });
        let shown = answer.clone();
        let server = FakeServer::start(move |request| {
            let body = if request.0.starts_with("GET") {
                shown.clone()
            } else if request.0.ends_with("/complete")
                || request.0.ends_with("/reject-all")
                || request.0.ends_with("/discard")
            {
                json!({ "finished": true, "review": null })
            } else {
                json!({ "finished": false, "review": shown })
            };
            (200, body.to_string())
        });
        let sync = clinician(&[&server.url]);
        let ids = (uuid(PATIENT), uuid(DRAFT), uuid(OTHER));

        let read = review(&sync, ids.0, ids.1, ids.2).await.unwrap();
        assert_eq!(
            (read.version, read.fields[0].state_words.as_str()),
            (5, "Awaiting review")
        );
        let decision = Decision {
            proposal_id: uuid(NOTE),
            decision_key: uuid(ACCOUNT),
            decision: "edited".to_owned(),
            edited_value: Some("Cough, edited.".to_owned()),
        };
        assert!(!decide(&sync, ids, 5, &decision).await.unwrap().finished);
        assert!(
            finish(&sync, ids, "complete", 6, true)
                .await
                .unwrap()
                .finished
        );
        assert!(
            finish(&sync, ids, "reject-all", 6, false)
                .await
                .unwrap()
                .finished
        );
        assert!(discard_review(&sync, ids).await.unwrap().finished);
        assert!(
            dismiss(&sync, ids, uuid(NOTE))
                .await
                .unwrap()
                .review
                .is_some()
        );

        let at = format!("/api/desktop/patients/{PATIENT}/notes/drafts/{DRAFT}/reviews/{OTHER}");
        let expected = [
            (format!("GET {at}"), None),
            (
                format!("POST {at}/decide"),
                Some(
                    json!({ "version": 5, "proposalId": NOTE, "decisionKey": ACCOUNT, "decision": "edited",
                    "editedValue": "Cough, edited." }),
                ),
            ),
            (
                format!("POST {at}/complete"),
                Some(json!({ "version": 6, "append": true })),
            ),
            (
                format!("POST {at}/reject-all"),
                Some(json!({ "version": 6, "append": false })),
            ),
            (format!("POST {at}/discard"), None),
            (format!("POST {at}/proposals/{NOTE}/dismiss"), None),
        ];
        let requests = server.requests();
        assert_eq!(requests.len(), expected.len());
        for (request, (path, body)) in requests.iter().zip(expected) {
            assert_eq!(request.0, path);
            let sent: Option<Value> =
                (!request.2.is_empty()).then(|| serde_json::from_str(&request.2).unwrap());
            assert_eq!(sent, body, "{path}");
        }

        // Read-only off-site: the page's words, a field's refusal.
        let refused = FakeServer::start(|_| {
            (
                400,
                json!({ "errors": { "review": ["Finish this review at the clinic."] } })
                    .to_string(),
            )
        });
        assert_eq!(
            decide(&clinician(&[&refused.url]), ids, 5, &decision)
                .await
                .unwrap_err(),
            Failed::Refused {
                words: "Finish this review at the clinic.".to_owned(),
                fields: BTreeMap::from([(
                    "review".to_owned(),
                    vec!["Finish this review at the clinic.".to_owned()]
                )]),
            }
        );
    }

    /// A dictation into a draft: started as its review with a review ID of the app's own, the recording sent in the
    /// service's chunk size in its own type, stopped, and staged, asked again while it is still being prepared.
    #[tokio::test]
    async fn a_dictation_is_started_sent_in_chunks_stopped_and_staged() {
        use std::sync::atomic::{AtomicUsize, Ordering};
        let stages = std::sync::Arc::new(AtomicUsize::new(0));
        let counted = stages.clone();
        let server = FakeServer::start(move |request| {
            let path = request.0.split_once(' ').unwrap().1;
            if path.contains("/for-note") {
                let sent: Value = serde_json::from_str(&request.2).unwrap();
                (201, json!({ "sessionId": "synthetic-session-0001", "maxSeconds": 180, "maxChunkBytes": 2,
                    "reviewId": sent["reviewId"], "draftId": DRAFT, "version": 2, "state": "recording" }).to_string())
            } else if path.contains("/stage") {
                if counted.fetch_add(1, Ordering::SeqCst) == 0 {
                    (409, json!({ "error": "not_ready", "message": "The dictation result is still being prepared. Try again shortly." }).to_string())
                } else {
                    (200, json!({ "errors": [], "version": 2 }).to_string())
                }
            } else {
                (200, json!({ "receivedSeq": 0 }).to_string())
            }
        });
        let sync = clinician(&[&server.url]);

        let dictated = dictate(
            &sync,
            (uuid(PATIENT), uuid(DRAFT)),
            2,
            "audio/webm;codecs=opus",
            b"abcde",
        )
        .await
        .unwrap();

        let requests = server.requests();
        let paths: Vec<&str> = requests.iter().map(|r| r.0.as_str()).collect();
        let at = "/api/desktop/offline-dictation";
        let review = dictated.review_id;
        assert_eq!(
            paths,
            [
                format!("POST {at}/for-note?patient={PATIENT}"),
                format!("POST {at}/synthetic-session-0001/audio?patient={PATIENT}&seq=0"),
                format!("POST {at}/synthetic-session-0001/audio?patient={PATIENT}&seq=1"),
                format!("POST {at}/synthetic-session-0001/audio?patient={PATIENT}&seq=2"),
                format!("POST {at}/synthetic-session-0001/stop?patient={PATIENT}"),
                format!("POST {at}/review/{review}/stage?patient={PATIENT}"),
                format!("POST {at}/review/{review}/stage?patient={PATIENT}"),
            ]
        );
        let started: Value = serde_json::from_str(&requests[0].2).unwrap();
        assert_eq!(
            started,
            json!({ "reviewId": review, "patientId": PATIENT, "draftId": DRAFT, "version": 2, "spokenLanguage": "en" })
        );
        assert_eq!(
            requests[1..4]
                .iter()
                .map(|r| r.2.as_str())
                .collect::<Vec<_>>(),
            ["ab", "cd", "e"]
        );
        let staged: Value = serde_json::from_str(&requests[5].2).unwrap();
        assert_eq!(staged, json!({ "version": 2 }));

        // The dictation API's own words when it refuses; nothing sent for a recording that isn't audio.
        let busy = FakeServer::start(|_| {
            (
                409,
                json!({ "error": "sign_in_ending", "message": "Sign in again before dictating." })
                    .to_string(),
            )
        });
        assert_eq!(
            dictate(
                &clinician(&[&busy.url]),
                (uuid(PATIENT), uuid(DRAFT)),
                2,
                "audio/mp4",
                b"a"
            )
            .await
            .unwrap_err(),
            Failed::Refused {
                words: "Sign in again before dictating.".to_owned(),
                fields: BTreeMap::new(),
            }
        );
        let empty = FakeServer::start(|_| (200, "{}".to_owned()));
        assert!(matches!(
            dictate(
                &clinician(&[&empty.url]),
                (uuid(PATIENT), uuid(DRAFT)),
                2,
                "text/plain",
                b"a"
            )
            .await,
            Err(Failed::Problem { .. })
        ));
        assert!(empty.requests().is_empty(), "nothing sent");
    }

    /// Listening: the consent with a review ID of the app's own, a chunk, the steps, staging and discarding, each as the
    /// Listen page's routes expect; a session ID or step the API wouldn't take is refused here, unsent.
    #[tokio::test]
    async fn listening_requests_are_the_ones_the_api_expects() {
        let server = FakeServer::start(|request| {
            let path = request.0.split_once(' ').unwrap().1;
            if path.contains("/ambient/start") {
                let sent: Value = serde_json::from_str(&request.2).unwrap();
                (201, json!({ "sessionId": "synthetic-visit-00001", "maxSeconds": 1200, "maxChunkBytes": 2097152,
                    "reviewId": sent["reviewId"], "draftId": DRAFT, "version": 2, "state": "recording" }).to_string())
            } else if request.0.starts_with("DELETE") {
                (204, String::new())
            } else {
                (
                    200,
                    json!({ "sorting": "awaiting_speakers", "quietSeconds": 3 }).to_string(),
                )
            }
        });
        let sync = clinician(&[&server.url]);
        let patient = uuid(PATIENT);

        let bound = listen_start(&sync, (patient, uuid(DRAFT)), 2, 2, "patient", true)
            .await
            .unwrap();
        let session = bound.session_id.clone();
        assert_eq!(
            listen_audio(&sync, patient, &session, 0, "audio/mp4", b"abc")
                .await
                .unwrap()["quietSeconds"],
            3
        );
        listen_step(&sync, patient, &session, "stop", None)
            .await
            .unwrap();
        let named = std::collections::BTreeMap::from([
            ("1".to_owned(), "clinician".to_owned()),
            ("2".to_owned(), "patient".to_owned()),
        ]);
        listen_step(&sync, patient, &session, "speakers", Some(&named))
            .await
            .unwrap();
        listen_step(&sync, patient, &session, "result", None)
            .await
            .unwrap();
        listen_stage(&sync, patient, bound.review_id, 2)
            .await
            .unwrap();
        listen_discard(&sync, patient, &session, bound.review_id)
            .await
            .unwrap();

        let at = "/api/desktop/offline-dictation";
        let review = bound.review_id;
        let requests = server.requests();
        assert_eq!(
            requests.iter().map(|r| r.0.as_str()).collect::<Vec<_>>(),
            [
                format!("POST {at}/ambient/start?patient={PATIENT}"),
                format!("POST {at}/ambient/{session}/audio?patient={PATIENT}&seq=0"),
                format!("POST {at}/ambient/{session}/stop?patient={PATIENT}"),
                format!("POST {at}/ambient/{session}/speakers?patient={PATIENT}"),
                format!("POST {at}/ambient/{session}/result?patient={PATIENT}"),
                format!("POST {at}/review/{review}/stage?patient={PATIENT}"),
                format!("POST {at}/review/{review}/discard?patient={PATIENT}"),
                format!("DELETE {at}/ambient/{session}?patient={PATIENT}"),
            ]
        );
        let consent: Value = serde_json::from_str(&requests[0].2).unwrap();
        assert_eq!(
            consent,
            json!({ "reviewId": review, "patientId": PATIENT, "draftId": DRAFT, "version": 2, "speakers": 2,
                "givenBy": "patient", "agreed": true })
        );
        let speakers: Value = serde_json::from_str(&requests[3].2).unwrap();
        assert_eq!(
            speakers,
            json!({ "speakers": { "1": "clinician", "2": "patient" } })
        );

        // Off the clinic's network: the API's words; a session ID it wouldn't take, nothing sent.
        let away = FakeServer::start(|_| {
            (404, json!({ "error": "not_at_the_clinic", "message": "Listening works only on the clinic's network." }).to_string())
        });
        assert_eq!(
            listen_start(
                &clinician(&[&away.url]),
                (patient, uuid(DRAFT)),
                2,
                2,
                "patient",
                true
            )
            .await
            .unwrap_err(),
            Failed::Refused {
                words: "Listening works only on the clinic's network.".to_owned(),
                fields: BTreeMap::new(),
            }
        );
        let unsent = FakeServer::start(|_| (200, "{}".to_owned()));
        let sync = clinician(&[&unsent.url]);
        assert!(
            listen_step(&sync, patient, "../../admin", "stop", None)
                .await
                .is_err()
        );
        assert!(
            listen_step(&sync, patient, "synthetic-visit-00001", "delete", None)
                .await
                .is_err()
        );
        assert!(unsent.requests().is_empty(), "nothing sent");
    }

    /// A session that isn't a clinician's is refused here, an administrator's included, and signed out the sign-in
    /// takes over: nothing reaches the network.
    #[tokio::test]
    async fn only_a_clinicians_session_is_sent() {
        let server = FakeServer::start(the_api);
        let admin = signed_in(&[&server.url], Some(&["Admin"]));
        let signed_out = signed_in(&[&server.url], None);
        let refused = Failed::Refused {
            words: NOT_CLINICIAN.to_owned(),
            fields: BTreeMap::new(),
        };

        assert_eq!(
            list(&admin, uuid(PATIENT), false).await.unwrap_err(),
            refused
        );
        assert_eq!(
            add_addendum(&admin, uuid(PATIENT), uuid(NOTE), "Text.", false)
                .await
                .unwrap_err(),
            refused
        );
        assert_eq!(
            note(&signed_out, uuid(PATIENT), uuid(NOTE), false)
                .await
                .unwrap_err(),
            Failed::Stopped {
                words: "Sign in to load the note.".to_owned()
            }
        );
        assert!(server.requests().is_empty(), "nothing sent");
    }

    /// Each failure kind reaches the page as its own kind: no server, an unconfirmed write (a 5xx or a hang-up, never
    /// sent again), the chart's refusal and a refusal in the page's words, a form's field messages by field, the
    /// sign-in's end, and anything else.
    #[tokio::test]
    async fn each_failure_reaches_the_page_as_its_kind() {
        let (patient, note_id, draft_id) = (uuid(PATIENT), uuid(NOTE), uuid(DRAFT));
        let address = nothing_there();
        let Failed::Unreachable { words } = list(&clinician(&[&address]), patient, false)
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
            sign(
                &clinician(&[&not_saved.url]),
                patient,
                draft_id,
                2,
                true,
                false
            )
            .await
            .unwrap_err(),
            Failed::Unknown {
                words: "Not saved. The clinic's server can't be reached.".to_owned()
            }
        );
        assert_eq!(not_saved.requests().len(), 1, "sent once");
        let hangs_up = FakeServer::start(|_| (HANG_UP, String::new()));
        let Failed::Unknown { .. } = discard(&clinician(&[&hangs_up.url]), patient, draft_id, 2)
            .await
            .unwrap_err()
        else {
            panic!("confirmed");
        };
        assert_eq!(hangs_up.requests().len(), 1, "sent once");

        let refuses = FakeServer::start(|request| {
            if request.0.ends_with("/addenda") {
                (
                    400,
                    json!({ "title": "One or more validation errors occurred.", "status": 400,
                        "errors": { "text": ["Addendum is required."] } })
                    .to_string(),
                )
            } else if request.0.ends_with("/sensitivity") {
                (
                    409,
                    json!({ "problem": "Already marked sensitive." }).to_string(),
                )
            } else if request.0.ends_with("/summaries") {
                (
                    403,
                    json!({ "problem": "To write a visit summary, add this patient to My patients." })
                        .to_string(),
                )
            } else if request.0.contains("/drafts/") {
                (
                    404,
                    json!({ "problem": "This draft isn't available. Check that the patient is in My patients and the draft is yours." })
                        .to_string(),
                )
            } else if request.0.starts_with("GET") && request.0.contains(&format!("/notes/{NOTE}"))
            {
                (429, "{}".to_owned())
            } else {
                (
                    403,
                    json!({ "problem": "Not one of your patients.", "code": "not-on-panel" })
                        .to_string(),
                )
            }
        });
        let sync = clinician(&[&refuses.url]);
        let refused = |words: &str| Failed::Refused {
            words: words.to_owned(),
            fields: BTreeMap::new(),
        };
        assert_eq!(
            add_addendum(&sync, patient, note_id, " ", false)
                .await
                .unwrap_err(),
            Failed::Refused {
                words: "Addendum is required.".to_owned(),
                fields: BTreeMap::from([(
                    "text".to_owned(),
                    vec!["Addendum is required.".to_owned()]
                )]),
            }
        );
        assert_eq!(
            change_sensitivity(&sync, patient, note_id, true, "Why.", None, None)
                .await
                .unwrap_err(),
            refused("Already marked sensitive.")
        );
        assert_eq!(
            release_summary(&sync, patient, note_id, ("a", "b", "c"), false)
                .await
                .unwrap_err(),
            refused("To write a visit summary, add this patient to My patients.")
        );
        assert_eq!(
            draft(&sync, patient, draft_id).await.unwrap_err(),
            refused(
                "This draft isn't available. Check that the patient is in My patients and the draft is yours."
            )
        );
        assert_eq!(
            list(&sync, patient, false).await.unwrap_err(),
            refused("Not one of your patients.")
        );
        assert_eq!(
            withdraw_summary(&sync, patient, note_id, uuid(OTHER), "Why.")
                .await
                .unwrap_err(),
            refused("Not one of your patients.")
        );
        assert_eq!(
            note(&sync, patient, note_id, false).await.unwrap_err(),
            Failed::Problem {
                words: "Couldn't load the note. The server answered 429 Too Many Requests."
                    .to_owned()
            }
        );

        let revoked = FakeServer::start(|_| (REVOKED_STATUS, "{}".to_owned()));
        let sync = clinician(&[&revoked.url]);
        assert!(matches!(
            list(&sync, patient, false).await.unwrap_err(),
            Failed::Stopped { .. }
        ));
        assert_eq!(
            sync.take_ending(),
            Some(crate::sync::Ending::Revoked),
            "handed on"
        );
    }
}
