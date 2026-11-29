//! The server's JSON: the sync API's, as the server defines it in src/Ehr.Web/Api/Sync/QuickTextSyncContract.cs, and
//! the desktop sign-in's, at /api/desktop.

use std::collections::BTreeMap;

use serde::{Deserialize, Serialize};
use uuid::Uuid;

/// A phrase as the server has saved it.
#[derive(Serialize, Deserialize, Clone, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct QuickText {
    pub id: Uuid,
    pub shortcut: String,
    pub body: String,
    pub version: i64,
    pub updated_at: String,
}

#[derive(Deserialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct PullResponse {
    /// A transaction ID, as a string because it's 64-bit.
    pub watermark: String,
    pub quick_texts: Vec<QuickText>,
}

#[derive(Serialize, Debug)]
pub struct PushRequest<'a> {
    pub operations: &'a [Operation],
}

/// One change to send. `key` identifies the change, so sending it again is harmless; `base_version` is the version
/// it started from, or none for a new phrase.
#[derive(Serialize, Deserialize, Clone, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Operation {
    pub key: Uuid,
    pub id: Uuid,
    pub base_version: Option<i64>,
    pub shortcut: String,
    pub body: String,
}

#[derive(Deserialize, Debug)]
pub struct PushResponse {
    pub results: Vec<PushResult>,
}

#[derive(Deserialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct PushResult {
    pub key: Uuid,
    pub outcome: Outcome,
    /// The phrase as it's saved now: the one just saved, or for a conflict, the phrase that conflicts.
    pub quick_text: Option<QuickText>,
    pub errors: Option<BTreeMap<String, Vec<String>>>,
}

#[derive(Deserialize, Debug, Clone, Copy, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum Outcome {
    Applied,
    /// Applied before, under the same key.
    Duplicate,
    /// The phrase changed since `base_version`, or another phrase has the shortcut.
    Conflict,
    Invalid,
}

/// A sign-in. `code` is from the person's authenticator app, or one of their recovery codes; `device` is a label the
/// server keeps with the session: "macos desktop".
#[derive(Serialize)]
pub struct SignIn<'a> {
    pub email: &'a str,
    pub password: &'a str,
    pub code: &'a str,
    pub device: &'a str,
}

/// What a sign-in returns, kept in the credential store (key.rs) until the person signs out here or signs in again.
/// Every sync request carries `token`. `expires_at` is kept but not acted on: the server says when a session is over,
/// with a 401.
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Session {
    pub token: String,
    pub display_name: String,
    pub expires_at: String,
    // Older servers and previously saved sessions lack this data. Quick text still works.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub offline_access: Option<OfflineAccess>,
    /// The account's roles ("Clinician", "Admin"). Older servers and previously saved sessions lack them: those signed in
    /// clinicians only.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub roles: Option<Vec<String>>,
    /// The server refused the token, without saying an administrator revoked it (the account disabled, its password or
    /// authenticator changed, the 30 days over): the session opens nothing here any more, but the token is kept and
    /// presented now and then, so that a revocation made afterwards still reaches this computer (the expansion plan's
    /// step 20, its final review).
    #[serde(default, skip_serializing_if = "is_false")]
    pub ended: bool,
    /// The clinic's time zone, an IANA name, which the window's own times are written in. Older servers and previously
    /// saved sessions lack it: the next sign-in brings it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub clinic_time_zone: Option<String>,
}

impl Session {
    /// Whether the account is a clinician's, one with both roles included: only a clinician has offline charts, drafts
    /// and recordings. A session that doesn't say is one, since only clinicians could sign in before roles were sent.
    pub fn is_clinician(&self) -> bool {
        self.roles
            .as_ref()
            .is_none_or(|roles| roles.iter().any(|role| role == "Clinician"))
    }

    /// Whether the account is an administrator's, one with both roles included: only an administrator has the
    /// administration screens (admin.rs). A session that doesn't say is a clinician's alone.
    pub fn is_admin(&self) -> bool {
        self.roles
            .as_ref()
            .is_some_and(|roles| roles.iter().any(|role| role == "Admin"))
    }
}

fn is_false(value: &bool) -> bool {
    !value
}

/// Whose the offline copy and the lock are, and until when the lock may open without a server. `clinician_id` is the
/// account's id, an administrator's too: the lock's record is kept under it, and a clinician's offline charts and drafts.
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OfflineAccess {
    pub clinician_id: Uuid,
    pub expires_unix_seconds: u64,
}

/// Why the server refused a sign-in, or another request (sync/request.rs), in words for the person.
#[derive(Deserialize)]
pub struct Refusal {
    pub problem: String,
}

/// Which copy of the clinic's data answered (CopyOf in DesktopApiContract.cs): `site`, "onprem" or "cloud"; its
/// `watermark`, kept but deciding nothing, since two answers with different data can carry the same one; and, from a
/// server new enough to send it, its write-ahead-log `position` as PostgreSQL prints it ("16/B374D848"), which orders
/// answers (ehr_desktop::charts::replaces). The patients API's answers carry it, and so does its refusal of a chart.
#[derive(Deserialize, Serialize, Debug, PartialEq, Clone)]
pub struct CopyOf {
    pub site: String,
    #[serde(default)]
    pub watermark: String,
    #[serde(default)]
    pub position: Option<String>,
}

/// ASP.NET's answer to a form that breaks a rule (Results.ValidationProblem): each field's messages, by field.
#[derive(Deserialize)]
pub struct ValidationProblem {
    pub errors: BTreeMap<String, Vec<String>>,
}
