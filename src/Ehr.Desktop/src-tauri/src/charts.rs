//! Chart snapshots downloaded for one clinician, stored in the same encrypted
//! database as their drafts, and when they were downloaded, which the app shows
//! beside them: only "Download my charts" refreshes them (the expansion plan's
//! step 19a).
//!
//! The Patients view (the app's patients.rs) keeps here too what the patients
//! API answered: the clinician's panel list, whole, and each chart the person
//! opened, beside the downloaded ones and marked apart (`downloaded = 0`). The
//! downloaded set alone is the Offline charts view's panel and the draft sync's
//! scope (`panel`, `contains`, `replace_panel`), so opening charts never widens
//! what the draft sync sends the server, which takes 25 at most.

use std::time::{SystemTime, UNIX_EPOCH};

use rusqlite::{Connection, OptionalExtension, Result, params};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

const SCHEMA: &str = "
    CREATE TABLE IF NOT EXISTS offline_charts (
        clinician_id TEXT NOT NULL,
        patient_id TEXT NOT NULL,
        name TEXT NOT NULL,
        mrn TEXT NOT NULL,
        chart TEXT NOT NULL,
        -- When this copy was fetched, in milliseconds since 1970 by this computer's clock; for a chart the patients
        -- API answered, the copy that answered (onprem or cloud), its watermark (kept, but deciding nothing) and its
        -- write-ahead-log position, which decides which answer is kept (`replaces`); for a downloaded chart, the copy
        -- and position the download's headers named, when they did; and whether it is one of \"Download my charts\"
        -- (1), or kept because the person opened it in the Patients view (0).
        fetched_at INTEGER,
        watermark TEXT,
        site TEXT,
        downloaded INTEGER NOT NULL DEFAULT 1,
        position TEXT,
        PRIMARY KEY (clinician_id, patient_id)
    );
    -- When each clinician's panel was last downloaded, in milliseconds since 1970 by this computer's clock, and the
    -- clinic's time zone its charts came with, to show that time in.
    CREATE TABLE IF NOT EXISTS offline_chart_downloads (
        clinician_id TEXT PRIMARY KEY,
        downloaded_at INTEGER NOT NULL,
        clinic_time_zone TEXT
    );
    -- The clinician's panel as the patients API last listed it, replaced whole with each answer kept; and when, from
    -- which copy, and whether more patients are on it than were listed.
    CREATE TABLE IF NOT EXISTS panel_patients (
        clinician_id TEXT NOT NULL,
        patient_id TEXT NOT NULL,
        family_name TEXT NOT NULL,
        given_name TEXT NOT NULL,
        mrn TEXT NOT NULL,
        birth_date TEXT NOT NULL,
        PRIMARY KEY (clinician_id, patient_id)
    );
    CREATE TABLE IF NOT EXISTS panel_state (
        clinician_id TEXT PRIMARY KEY,
        fetched_at INTEGER NOT NULL,
        watermark TEXT NOT NULL,
        site TEXT NOT NULL,
        more INTEGER NOT NULL,
        position TEXT
    );
";

/// The columns added since a table was first made, for a store made before them: by the Patients view to
/// offline_charts, whose charts were all downloaded then, so they get `downloaded = 1`; and the copy's position to
/// offline_charts and panel_state, none for what was kept before it was sent.
const ADDED: [(&str, &str, &str); 6] = [
    ("offline_charts", "fetched_at", "fetched_at INTEGER"),
    ("offline_charts", "watermark", "watermark TEXT"),
    ("offline_charts", "site", "site TEXT"),
    (
        "offline_charts",
        "downloaded",
        "downloaded INTEGER NOT NULL DEFAULT 1",
    ),
    ("offline_charts", "position", "position TEXT"),
    ("panel_state", "position", "position TEXT"),
];

/// The clinic's own copy (AuditSource's name for the on-prem app).
pub const ONPREM: &str = "onprem";

/// A write-ahead-log position as PostgreSQL prints it, "16/B374D848": its high and low 32 bits in hex, as one number.
/// None for anything else.
pub fn position(text: &str) -> Option<u64> {
    let (high, low) = text.split_once('/')?;
    let high = u32::from_str_radix(high, 16).ok()?;
    let low = u32::from_str_radix(low, 16).ok()?;
    Some((u64::from(high) << 32) | u64::from(low))
}

/// Whether an answer from the copy `site` at `answer`, its position if it named one, replaces what is kept: `kept` is
/// None when nothing is, and otherwise the kept copy's position, if it has one.
///
/// The clinic's own copy (`onprem`) is authoritative, even after a restore, and always replaces. The cloud's copy, a
/// read replica that can lag, names a position its answer contains at least, and the clinic's one its answer contains
/// at most (CopyOf in DesktopApiContract.cs): so a cloud answer at or past the kept copy's position is at least as
/// new, and replaces it, and one behind it doesn't. Between servers too old to send a position, a cloud answer
/// replaces a copy kept with none, as before. A position-less answer never replaces a copy that has a position, nor a
/// positioned answer a copy kept with none, since neither can be ordered against the other: the clinic's next answer
/// settles it. A position that isn't one orders nothing either. Watermarks decide nothing: two answers with different
/// data can carry the same one.
pub fn replaces(kept: Option<Option<&str>>, site: &str, answer: Option<&str>) -> bool {
    if site == ONPREM {
        return true;
    }
    let Some(kept) = kept else {
        return true;
    };
    match (kept, answer) {
        (None, None) => true,
        (Some(kept), Some(answer)) => position(kept)
            .zip(position(answer))
            .is_some_and(|(kept, answer)| answer >= kept),
        _ => false,
    }
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Chart {
    pub id: Uuid,
    pub name: String,
    pub mrn: String,
    pub birth_date: String,
    pub gender: String,
    pub allergies: Vec<Allergy>,
    pub medications: Vec<Medication>,
    pub conditions: Vec<Condition>,
    pub visits: Vec<Visit>,
    /// How many sensitive diagnoses, medications and signed notes the server left out:
    /// they are never kept offline. Absent from copies made before it was sent.
    #[serde(default)]
    pub sensitive_not_kept: u32,
    /// What the allergy list is: "listed", "none-known" or "not-recorded".
    /// Absent from copies made before it was sent.
    #[serde(default)]
    pub allergy_status: Option<String>,
    /// The latest signed notes that aren't sensitive, newest first, each with
    /// its addenda in order. Absent from copies made before they were sent.
    #[serde(default)]
    pub notes: Vec<SignedNote>,
    /// The clinic's time zone, an IANA name: this copy's times are shown in
    /// it, labeled. Absent from copies made before it was sent, which are
    /// shown in UTC as before.
    #[serde(default)]
    pub clinic_time_zone: Option<String>,
    /// The newest value of each vital sign, as the server formatted and flagged
    /// it: sent with the patients API's chart only. None in a downloaded copy,
    /// and in one stored before it was sent.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub latest_vitals: Option<Vec<Vital>>,
    /// The patient's family and given names apart, for "Family, Given"
    /// (`name` is given name first). Absent from copies made before they
    /// were kept, and from an older server's.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub family_name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub given_name: Option<String>,
}

/// A vital sign's newest value as the web chart shows it (CachedVital in
/// DesktopApiContract.cs): the server worked out its flags and direction.
#[derive(Deserialize, Serialize, Clone, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Vital {
    pub code: String,
    pub display: String,
    pub shown: String,
    pub unit: Option<String>,
    pub taken_at: String,
    #[serde(default)]
    pub flags: Vec<String>,
    pub direction: Option<String>,
    pub previous_shown: Option<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SignedNote {
    pub signed_at: String,
    pub signer: String,
    /// The note's History as signed or, for a note signed in four sections
    /// (the expansion plan's step 14), its Subjective and Objective, each
    /// under its heading: what a build that knows only History shows.
    pub history: String,
    /// A note signed in four sections: shown in place of History. Absent
    /// from notes signed before then, and from copies made before step 14.
    #[serde(default)]
    pub subjective: Option<String>,
    #[serde(default)]
    pub objective: Option<String>,
    pub assessment: String,
    pub plan: String,
    #[serde(default)]
    pub addenda: Vec<Addendum>,
    /// How many sensitive addenda the note has that the server left out.
    #[serde(default)]
    pub sensitive_addenda_not_kept: u32,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Addendum {
    pub signed_at: String,
    pub author: String,
    pub text: String,
    /// Written by someone other than the note's signer.
    #[serde(default)]
    pub not_note_author: bool,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Allergy {
    pub display: String,
    pub reaction: Option<String>,
    pub criticality: Option<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Medication {
    pub display: String,
    pub dosage: Option<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Condition {
    pub display: String,
    pub onset_date: Option<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Visit {
    pub period_start: String,
    pub reason: Option<String>,
    pub systolic_mm_hg: Option<i16>,
    pub diastolic_mm_hg: Option<i16>,
    pub heart_rate_per_minute: Option<i16>,
}

/// When a clinician's offline charts were last downloaded: `at` in milliseconds since 1970, shown in the clinic's
/// time zone when the charts named one.
#[derive(Serialize, Clone, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Updated {
    pub at: i64,
    pub clinic_time_zone: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ChartSummary {
    pub id: String,
    pub name: String,
    pub mrn: String,
    /// From the kept chart, when it has them (Chart::family_name).
    pub family_name: Option<String>,
    pub given_name: Option<String>,
}

pub fn initialize(connection: &Connection) -> Result<()> {
    connection.execute_batch(SCHEMA)?;
    // A store made before a column was added has its table without it: it is added in place.
    for (table, column, definition) in ADDED {
        let has: bool = connection.query_row(
            "SELECT EXISTS (SELECT 1 FROM pragma_table_info(?1) WHERE name = ?2)",
            [table, column],
            |row| row.get(0),
        )?;
        if !has {
            connection.execute_batch(&format!("ALTER TABLE {table} ADD COLUMN {definition}"))?;
        }
    }
    // clinic_zone's lookup, run on every redraw under the store's lock: without it, it decodes every kept chart. Made
    // here, not in SCHEMA, because a store from before fetched_at has the column only after the loop above. The planner
    // uses it only for clinic_zone's exact expression.
    connection.execute_batch(
        "CREATE INDEX IF NOT EXISTS offline_charts_zone
             ON offline_charts (clinician_id, fetched_at, json_extract(chart, '$.clinicTimeZone'))",
    )?;
    Ok(())
}

/// Now, in milliseconds since 1970 by this computer's clock.
pub fn now_millis() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |since| {
            i64::try_from(since.as_millis()).unwrap_or(i64::MAX)
        })
}

fn to_json(chart: &Chart) -> Result<String> {
    serde_json::to_string(chart)
        .map_err(|error| rusqlite::Error::ToSqlConversionFailure(Box::new(error)))
}

/// Update only this clinician's downloaded panel. Removing a chart hides it offline but
/// preserves the clinician's unsent drafts. A chart kept from the Patients view joins the
/// downloaded set when the download lists it; the others stay as they were. `copy` is the copy
/// and position the download's headers named, (site, position), when they named one.
pub fn replace_panel(
    connection: &mut Connection,
    owner: Uuid,
    panel: &[Chart],
    copy: Option<(&str, Option<&str>)>,
) -> Result<()> {
    let (site, position) = copy.map_or((None, None), |(site, position)| (Some(site), position));
    let tx = connection.transaction()?;
    let owner = owner.to_string();
    let now = now_millis();
    tx.execute(
        "DELETE FROM offline_charts WHERE clinician_id = ?1 AND downloaded = 1",
        [&owner],
    )?;
    for chart in panel {
        // The download is the clinic's server's answer (the cloud app forwards it), with no watermark: it replaces a
        // chart kept from the Patients view, and keeps the copy and position its headers named, so that the next
        // answer from either copy is kept over it as `replaces` allows.
        tx.execute(
            "INSERT INTO offline_charts (clinician_id, patient_id, name, mrn, chart, fetched_at, site, position,
                 downloaded)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, 1)
             ON CONFLICT (clinician_id, patient_id) DO UPDATE SET name = excluded.name, mrn = excluded.mrn,
                 chart = excluded.chart, fetched_at = excluded.fetched_at, watermark = NULL, site = excluded.site,
                 position = excluded.position, downloaded = 1",
            params![
                owner,
                chart.id.to_string(),
                chart.name,
                chart.mrn,
                to_json(chart)?,
                now,
                site,
                position
            ],
        )?;
    }
    let zone = panel
        .iter()
        .find_map(|chart| chart.clinic_time_zone.clone());
    tx.execute(
        "INSERT INTO offline_chart_downloads (clinician_id, downloaded_at, clinic_time_zone) VALUES (?1, ?2, ?3)
         ON CONFLICT (clinician_id) DO UPDATE SET downloaded_at = excluded.downloaded_at,
             clinic_time_zone = excluded.clinic_time_zone",
        params![owner, now, zone],
    )?;
    tx.commit()
}

/// When this clinician's charts were last downloaded; none for charts downloaded before this was kept, or never.
pub fn updated(connection: &Connection, owner: Uuid) -> Result<Option<Updated>> {
    connection
        .query_row(
            "SELECT downloaded_at, clinic_time_zone FROM offline_chart_downloads WHERE clinician_id = ?1",
            [owner.to_string()],
            |row| {
                Ok(Updated {
                    at: row.get(0)?,
                    clinic_time_zone: row.get(1)?,
                })
            },
        )
        .optional()
}

/// The downloaded set: the Offline charts view's panel, and the draft sync's scope.
pub fn panel(connection: &Connection, owner: Uuid) -> Result<Vec<ChartSummary>> {
    let mut statement = connection.prepare(
        "SELECT patient_id, name, mrn, json_extract(chart, '$.familyName'),
                json_extract(chart, '$.givenName') FROM offline_charts
         WHERE clinician_id = ?1 AND downloaded = 1 ORDER BY name, patient_id",
    )?;
    let rows = statement.query_map([owner.to_string()], |row| {
        Ok(ChartSummary {
            id: row.get(0)?,
            name: row.get(1)?,
            mrn: row.get(2)?,
            family_name: row.get(3)?,
            given_name: row.get(4)?,
        })
    })?;
    rows.collect()
}

/// Whether the chart is in the downloaded set, where drafts and recordings are written.
pub fn contains(connection: &Connection, owner: Uuid, patient: Uuid) -> Result<bool> {
    connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM offline_charts WHERE clinician_id = ?1 AND patient_id = ?2 AND downloaded = 1)",
        params![owner.to_string(), patient.to_string()],
        |row| row.get(0),
    )
}

pub fn get(connection: &Connection, owner: Uuid, patient: Uuid) -> Result<Option<Chart>> {
    connection
        .query_row(
            "SELECT chart FROM offline_charts WHERE clinician_id = ?1 AND patient_id = ?2",
            params![owner.to_string(), patient.to_string()],
            |row| {
                let json: String = row.get(0)?;
                serde_json::from_str(&json).map_err(|error| {
                    rusqlite::Error::FromSqlConversionFailure(
                        0,
                        rusqlite::types::Type::Text,
                        Box::new(error),
                    )
                })
            },
        )
        .optional()
}

/// A chart kept on this computer, with when it was fetched and, for one the patients API answered or a download's
/// headers named, which copy answered, its watermark and its position.
pub struct Stored {
    pub chart: Chart,
    pub fetched_at: Option<i64>,
    pub watermark: Option<String>,
    pub site: Option<String>,
    pub position: Option<String>,
    pub downloaded: bool,
}

/// A chart kept on this computer, downloaded or opened.
pub fn stored(connection: &Connection, owner: Uuid, patient: Uuid) -> Result<Option<Stored>> {
    connection
        .query_row(
            "SELECT chart, fetched_at, watermark, site, downloaded, position FROM offline_charts
             WHERE clinician_id = ?1 AND patient_id = ?2",
            params![owner.to_string(), patient.to_string()],
            |row| {
                let json: String = row.get(0)?;
                let chart = serde_json::from_str(&json).map_err(|error| {
                    rusqlite::Error::FromSqlConversionFailure(
                        0,
                        rusqlite::types::Type::Text,
                        Box::new(error),
                    )
                })?;
                Ok(Stored {
                    chart,
                    fetched_at: row.get(1)?,
                    watermark: row.get(2)?,
                    site: row.get(3)?,
                    position: row.get(5)?,
                    downloaded: row.get(4)?,
                })
            },
        )
        .optional()
}

/// Keeps a chart the patients API answered, fetched at `fetched_at` from the copy `site` at `watermark` and
/// `position`: a new one outside the downloaded set, one already kept replaced where it is.
pub fn keep_chart(
    connection: &Connection,
    owner: Uuid,
    chart: &Chart,
    fetched_at: i64,
    watermark: &str,
    site: &str,
    position: Option<&str>,
) -> Result<()> {
    connection.execute(
        "INSERT INTO offline_charts (clinician_id, patient_id, name, mrn, chart, fetched_at, watermark, site, position,
             downloaded)
         VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, 0)
         ON CONFLICT (clinician_id, patient_id) DO UPDATE SET name = excluded.name, mrn = excluded.mrn,
             chart = excluded.chart, fetched_at = excluded.fetched_at, watermark = excluded.watermark,
             site = excluded.site, position = excluded.position",
        params![
            owner.to_string(),
            chart.id.to_string(),
            chart.name,
            chart.mrn,
            to_json(chart)?,
            fetched_at,
            watermark,
            site,
            position
        ],
    )?;
    Ok(())
}

/// Removes a kept chart, downloaded or not. Its unsent drafts and recordings stay, as replace_panel keeps them.
pub fn remove_chart(connection: &Connection, owner: Uuid, patient: Uuid) -> Result<()> {
    connection.execute(
        "DELETE FROM offline_charts WHERE clinician_id = ?1 AND patient_id = ?2",
        params![owner.to_string(), patient.to_string()],
    )?;
    Ok(())
}

/// clinic_zone's query: offline_charts_zone (initialize) answers it only while its expression is the index's.
const ZONE: &str = "SELECT json_extract(chart, '$.clinicTimeZone') AS zone FROM offline_charts
     WHERE clinician_id = ?1 AND zone IS NOT NULL ORDER BY fetched_at DESC LIMIT 1";

/// The clinic's time zone, as the newest chart kept for this clinician named it; none when none did.
pub fn clinic_zone(connection: &Connection, owner: Uuid) -> Result<Option<String>> {
    connection
        .query_row(ZONE, [owner.to_string()], |row| row.get(0))
        .optional()
}

/// A patient on the clinician's panel, as the patients API listed them.
#[derive(Clone, Debug, PartialEq)]
pub struct PanelPatient {
    pub id: Uuid,
    pub family_name: String,
    pub given_name: String,
    pub mrn: String,
    pub birth_date: String,
}

/// When the panel list was fetched, from which copy at which watermark (kept, deciding nothing) and position, and
/// whether more are on the panel.
#[derive(Clone, Debug, PartialEq)]
pub struct PanelState {
    pub fetched_at: i64,
    pub watermark: String,
    pub site: String,
    pub position: Option<String>,
    pub more: bool,
}

const PANEL_PATIENT: &str =
    "SELECT patient_id, family_name, given_name, mrn, birth_date FROM panel_patients";

fn panel_patient_row(row: &rusqlite::Row) -> Result<PanelPatient> {
    let id: String = row.get(0)?;
    Ok(PanelPatient {
        id: id.parse().map_err(|error| {
            rusqlite::Error::FromSqlConversionFailure(
                0,
                rusqlite::types::Type::Text,
                Box::new(error),
            )
        })?,
        family_name: row.get(1)?,
        given_name: row.get(2)?,
        mrn: row.get(3)?,
        birth_date: row.get(4)?,
    })
}

/// One patient on the clinician's panel list, if listed.
pub fn panel_patient(
    connection: &Connection,
    owner: Uuid,
    patient: Uuid,
) -> Result<Option<PanelPatient>> {
    connection
        .query_row(
            &format!("{PANEL_PATIENT} WHERE clinician_id = ?1 AND patient_id = ?2"),
            params![owner.to_string(), patient.to_string()],
            panel_patient_row,
        )
        .optional()
}

/// The panel list kept for this clinician, in name order, and its state; none until one was kept.
pub fn panel_list(
    connection: &Connection,
    owner: Uuid,
) -> Result<(Vec<PanelPatient>, Option<PanelState>)> {
    let owner = owner.to_string();
    let patients = connection
        .prepare(&format!(
            "{PANEL_PATIENT} WHERE clinician_id = ?1 ORDER BY family_name, given_name, patient_id"
        ))?
        .query_map([&owner], panel_patient_row)?
        .collect::<Result<Vec<_>>>()?;
    let state = connection
        .query_row(
            "SELECT fetched_at, watermark, site, more, position FROM panel_state WHERE clinician_id = ?1",
            [&owner],
            |row| {
                Ok(PanelState {
                    fetched_at: row.get(0)?,
                    watermark: row.get(1)?,
                    site: row.get(2)?,
                    position: row.get(4)?,
                    more: row.get(3)?,
                })
            },
        )
        .optional()?;
    Ok((patients, state))
}

/// Replaces this clinician's panel list whole, and prunes the charts kept from the Patients view whose patient it no
/// longer lists: never a downloaded one (the download decides those), nor one with drafts or recordings not yet sent.
/// A list that says more patients are on the panel than it lists prunes nothing: it holds only the first of them, and
/// the others' charts are as much on the panel as before. And a chart is pruned only when the list's copy would
/// replace the chart's own (`replaces`), so that a list from a lagging copy never prunes a chart a newer copy answered.
pub fn replace_panel_list(
    connection: &mut Connection,
    owner: Uuid,
    patients: &[PanelPatient],
    state: &PanelState,
) -> Result<()> {
    let tx = connection.transaction()?;
    let owner = owner.to_string();
    tx.execute(
        "DELETE FROM panel_patients WHERE clinician_id = ?1",
        [&owner],
    )?;
    for patient in patients {
        tx.execute(
            "INSERT INTO panel_patients (clinician_id, patient_id, family_name, given_name, mrn, birth_date)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
            params![
                owner,
                patient.id.to_string(),
                patient.family_name,
                patient.given_name,
                patient.mrn,
                patient.birth_date
            ],
        )?;
    }
    tx.execute(
        "INSERT INTO panel_state (clinician_id, fetched_at, watermark, site, more, position)
         VALUES (?1, ?2, ?3, ?4, ?5, ?6)
         ON CONFLICT (clinician_id) DO UPDATE SET fetched_at = excluded.fetched_at,
             watermark = excluded.watermark, site = excluded.site, more = excluded.more,
             position = excluded.position",
        params![
            owner,
            state.fetched_at,
            state.watermark,
            state.site,
            state.more,
            state.position
        ],
    )?;
    if state.more {
        return tx.commit();
    }
    // A draft not yet sent is any but one the server has (synced, or withheld as sensitive), and a recording is kept
    // until it is transcribed (draft_sync.rs, recordings.rs): their charts stay.
    let unlisted = tx
        .prepare(
            "SELECT patient_id, position FROM offline_charts
             WHERE clinician_id = ?1 AND downloaded = 0
               AND patient_id NOT IN (SELECT patient_id FROM panel_patients WHERE clinician_id = ?1)
               AND NOT EXISTS (SELECT 1 FROM clinical_drafts d LEFT JOIN clinical_draft_sync s ON s.id = d.id
                               WHERE d.clinician_id = ?1 AND d.patient_id = offline_charts.patient_id
                                 AND coalesce(s.state, 'pending') NOT IN ('synced', 'withheld'))
               AND NOT EXISTS (SELECT 1 FROM clinical_recordings r
                               WHERE r.owner = ?1 AND r.patient = offline_charts.patient_id)",
        )?
        .query_map([&owner], |row| {
            Ok((row.get::<_, String>(0)?, row.get::<_, Option<String>>(1)?))
        })?
        .collect::<Result<Vec<_>>>()?;
    for (patient, position) in unlisted {
        if replaces(
            Some(position.as_deref()),
            &state.site,
            state.position.as_deref(),
        ) {
            tx.execute(
                "DELETE FROM offline_charts WHERE clinician_id = ?1 AND patient_id = ?2",
                params![owner, patient],
            )?;
        }
    }
    tx.commit()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The expansion plan's step 19a: downloading a panel records when, with the clinic's time zone its charts came
    /// with, for that clinician only, and a later download moves it on.
    #[test]
    fn a_download_records_when_it_was_made() {
        let mut db = Connection::open_in_memory().unwrap();
        initialize(&db).unwrap();
        let (owner, colleague) = (Uuid::now_v7(), Uuid::now_v7());
        let chart: Chart = serde_json::from_str(
            r#"{"id":"018f0000-0000-7000-8000-000000000001","name":"Synthetic Patient","mrn":"SYN1","birthDate":"1980-01-01",
            "gender":"unknown","allergies":[],"medications":[],"conditions":[],"visits":[],"clinicTimeZone":"America/Chicago"}"#,
        )
        .unwrap();
        assert_eq!(updated(&db, owner).unwrap(), None);

        let before = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_millis();
        replace_panel(&mut db, owner, &[chart], None).unwrap();
        let first = updated(&db, owner).unwrap().unwrap();
        assert!(i64::try_from(before).unwrap() <= first.at);
        assert_eq!(first.clinic_time_zone.as_deref(), Some("America/Chicago"));
        assert_eq!(updated(&db, colleague).unwrap(), None);

        std::thread::sleep(std::time::Duration::from_millis(5));
        replace_panel(&mut db, owner, &[], None).unwrap();
        let second = updated(&db, owner).unwrap().unwrap();
        assert!(second.at > first.at);
        assert_eq!(second.clinic_time_zone, None);
    }

    /// The downloaded set names each patient's family and given names apart when the server sent them, and none for a
    /// chart from an older server, whose `name` stays as it came.
    #[test]
    fn the_downloaded_set_names_family_and_given_apart() {
        let mut db = Connection::open_in_memory().unwrap();
        initialize(&db).unwrap();
        let owner = Uuid::now_v7();
        let chart = |id: &str, names: &str| -> Chart {
            serde_json::from_str(&format!(
                r#"{{"id":"{id}","name":"Avery Synthetic","mrn":"SYN1","birthDate":"1980-01-01","gender":"unknown",
                "allergies":[],"medications":[],"conditions":[],"visits":[]{names}}}"#
            ))
            .unwrap()
        };
        let named = chart(
            "018f0000-0000-7000-8000-000000000001",
            r#","familyName":"Synthetic","givenName":"Avery""#,
        );
        let older = chart("018f0000-0000-7000-8000-000000000002", "");
        replace_panel(&mut db, owner, &[named, older], None).unwrap();

        let listed: Vec<_> = panel(&db, owner)
            .unwrap()
            .into_iter()
            .map(|c| (c.id, c.name, c.family_name, c.given_name))
            .collect();
        assert_eq!(
            listed,
            [
                (
                    "018f0000-0000-7000-8000-000000000001".to_owned(),
                    "Avery Synthetic".to_owned(),
                    Some("Synthetic".to_owned()),
                    Some("Avery".to_owned())
                ),
                (
                    "018f0000-0000-7000-8000-000000000002".to_owned(),
                    "Avery Synthetic".to_owned(),
                    None,
                    None
                ),
            ]
        );
        let kept = get(
            &db,
            owner,
            "018f0000-0000-7000-8000-000000000001".parse().unwrap(),
        )
        .unwrap()
        .unwrap();
        assert_eq!(
            (kept.family_name.as_deref(), kept.given_name.as_deref()),
            (Some("Synthetic"), Some("Avery"))
        );
    }

    /// A store made before the Patients view gains its columns and tables in place, its charts kept and taken for
    /// downloaded ones, so the draft sync's scope is what it was; starting again changes nothing more.
    #[test]
    fn an_existing_store_gains_the_new_columns_and_tables() {
        let db = Connection::open_in_memory().unwrap();
        db.execute_batch(
            "CREATE TABLE offline_charts (clinician_id TEXT NOT NULL, patient_id TEXT NOT NULL, name TEXT NOT NULL,
                 mrn TEXT NOT NULL, chart TEXT NOT NULL, PRIMARY KEY (clinician_id, patient_id));
             CREATE TABLE offline_chart_downloads (clinician_id TEXT PRIMARY KEY, downloaded_at INTEGER NOT NULL,
                 clinic_time_zone TEXT);",
        )
        .unwrap();
        let owner = Uuid::now_v7();
        let chart = r#"{"id":"018f0000-0000-7000-8000-000000000001","name":"Synthetic Patient","mrn":"SYN1",
            "birthDate":"1980-01-01","gender":"unknown","allergies":[],"medications":[],"conditions":[],"visits":[]}"#;
        db.execute(
            "INSERT INTO offline_charts VALUES (?1, '018f0000-0000-7000-8000-000000000001', 'Synthetic Patient', 'SYN1', ?2)",
            params![owner.to_string(), chart],
        )
        .unwrap();

        initialize(&db).unwrap();
        initialize(&db).unwrap();

        let columns: Vec<String> = db
            .prepare("SELECT name FROM pragma_table_info('offline_charts')")
            .unwrap()
            .query_map([], |row| row.get(0))
            .unwrap()
            .collect::<Result<_>>()
            .unwrap();
        for column in ["fetched_at", "watermark", "site", "downloaded"] {
            assert!(columns.iter().any(|name| name == column), "{column}");
        }
        assert_eq!(panel(&db, owner).unwrap().len(), 1, "taken for downloaded");
        let patient = "018f0000-0000-7000-8000-000000000001".parse().unwrap();
        assert!(contains(&db, owner, patient).unwrap());
        let kept = stored(&db, owner, patient).unwrap().unwrap();
        assert!(kept.downloaded);
        assert_eq!((kept.fetched_at, kept.watermark), (None, None));
        assert_eq!(panel_list(&db, owner).unwrap(), (vec![], None));
    }

    /// A store made by the Patients view before the copy's position was sent gains a position column on its kept charts
    /// and on its panel list's state, in place: what was kept stays, with no position, and starting again changes
    /// nothing more.
    #[test]
    fn an_existing_store_gains_the_position_columns() {
        let db = Connection::open_in_memory().unwrap();
        db.execute_batch(
            "CREATE TABLE offline_charts (clinician_id TEXT NOT NULL, patient_id TEXT NOT NULL, name TEXT NOT NULL,
                 mrn TEXT NOT NULL, chart TEXT NOT NULL, fetched_at INTEGER, watermark TEXT, site TEXT,
                 downloaded INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (clinician_id, patient_id));
             CREATE TABLE panel_state (clinician_id TEXT PRIMARY KEY, fetched_at INTEGER NOT NULL,
                 watermark TEXT NOT NULL, site TEXT NOT NULL, more INTEGER NOT NULL);",
        )
        .unwrap();
        let owner = Uuid::now_v7();
        let chart = r#"{"id":"018f0000-0000-7000-8000-000000000001","name":"Synthetic Patient","mrn":"SYN1",
            "birthDate":"1980-01-01","gender":"unknown","allergies":[],"medications":[],"conditions":[],"visits":[]}"#;
        db.execute(
            "INSERT INTO offline_charts VALUES (?1, '018f0000-0000-7000-8000-000000000001', 'Synthetic Patient', 'SYN1',
                 ?2, 5, '100', 'cloud', 0)",
            params![owner.to_string(), chart],
        )
        .unwrap();
        db.execute(
            "INSERT INTO panel_state VALUES (?1, 5, '100', 'cloud', 0)",
            [owner.to_string()],
        )
        .unwrap();

        initialize(&db).unwrap();
        initialize(&db).unwrap();

        for table in ["offline_charts", "panel_state"] {
            let has: bool = db
                .query_row(
                    "SELECT EXISTS (SELECT 1 FROM pragma_table_info(?1) WHERE name = 'position')",
                    [table],
                    |row| row.get(0),
                )
                .unwrap();
            assert!(has, "{table}");
        }
        let patient = "018f0000-0000-7000-8000-000000000001".parse().unwrap();
        let kept = stored(&db, owner, patient).unwrap().unwrap();
        assert_eq!(
            (
                kept.site.as_deref(),
                kept.watermark.as_deref(),
                kept.position
            ),
            (Some("cloud"), Some("100"), None)
        );
        let state = panel_list(&db, owner).unwrap().1.unwrap();
        assert_eq!((state.watermark.as_str(), state.position), ("100", None));
    }

    /// The clinic's zone is read from the index alone, in a new store and in one made before fetched_at.
    #[test]
    fn the_clinic_zone_is_read_from_its_index() {
        let new = Connection::open_in_memory().unwrap();
        let old = Connection::open_in_memory().unwrap();
        old.execute_batch(
            "CREATE TABLE offline_charts (clinician_id TEXT NOT NULL, patient_id TEXT NOT NULL, name TEXT NOT NULL,
                 mrn TEXT NOT NULL, chart TEXT NOT NULL, PRIMARY KEY (clinician_id, patient_id));",
        )
        .unwrap();
        for db in [new, old] {
            initialize(&db).unwrap();
            let plan: String = db
                .query_row(&format!("EXPLAIN QUERY PLAN {ZONE}"), ["x"], |row| {
                    row.get(3)
                })
                .unwrap();
            assert!(
                plan.contains("USING COVERING INDEX offline_charts_zone"),
                "{plan}"
            );
        }
    }

    /// A position is read as PostgreSQL prints one, its high and low 32 bits in hex; anything else is none.
    #[test]
    fn a_position_is_read_as_postgresql_prints_it() {
        assert_eq!(position("16/B374D848"), Some((0x16 << 32) | 0xB374_D848));
        assert_eq!(position("0/0"), Some(0));
        assert!(position("1/0") > position("0/FFFFFFFF"));
        for not_one in ["", "16", "16/", "/1", "G/1", "1/100000000", "100"] {
            assert_eq!(position(not_one), None, "{not_one:?}");
        }
    }

    /// The expansion plan's step 10: a chart copy carries signed notes and their addenda, and a copy stored before
    /// they were sent (no `notes` at all) still reads, as a chart with none.
    #[test]
    fn a_chart_copy_reads_with_signed_notes_and_without_them() {
        let old = r#"{"id":"018f0000-0000-7000-8000-000000000001","name":"Synthetic Patient","mrn":"SYN1","birthDate":"1980-01-01",
            "gender":"unknown","allergies":[],"medications":[],"conditions":[],"visits":[]}"#;
        let chart: Chart = serde_json::from_str(old).unwrap();
        assert!(chart.notes.is_empty());

        let new = r#"{"id":"018f0000-0000-7000-8000-000000000001","name":"Synthetic Patient","mrn":"SYN1","birthDate":"1980-01-01",
            "gender":"unknown","allergies":[],"medications":[],"conditions":[],"visits":[],"sensitiveNotKept":1,
            "notes":[{"signedAt":"2026-11-19T06:00:17Z","signer":"Dr. Test","history":"H","assessment":"A","plan":"P",
                "addenda":[{"signedAt":"2026-11-19T07:00:00Z","author":"Dr. Colleague","text":"Synthetic addendum"}],
                "sensitiveAddendaNotKept":2}]}"#;
        let chart: Chart = serde_json::from_str(new).unwrap();
        let again: Chart = serde_json::from_str(&serde_json::to_string(&chart).unwrap()).unwrap();
        assert_eq!(again.notes.len(), 1);
        assert_eq!(again.notes[0].addenda[0].author, "Dr. Colleague");
        assert_eq!(again.notes[0].sensitive_addenda_not_kept, 2);
        assert_eq!(again.notes[0].subjective, None);
    }

    /// The expansion plan's step 14: a note signed in four sections carries
    /// Subjective and Objective, which survive storing; and a build from
    /// before them, which knows only History, still reads the copy, with the
    /// two sections under History.
    #[test]
    fn a_four_section_note_reads_here_and_in_a_build_that_knows_only_history() {
        let new = r#"{"id":"018f0000-0000-7000-8000-000000000001","name":"Synthetic Patient","mrn":"SYN1","birthDate":"1980-01-01",
            "gender":"unknown","allergies":[],"medications":[],"conditions":[],"visits":[],
            "notes":[{"signedAt":"2026-11-22T06:00:17Z","signer":"Dr. Test","history":"Subjective\nS\n\nObjective\nO",
                "assessment":"A","plan":"P","addenda":[],"sensitiveAddendaNotKept":0,"subjective":"S","objective":"O"}]}"#;
        let chart: Chart = serde_json::from_str(new).unwrap();
        let again: Chart = serde_json::from_str(&serde_json::to_string(&chart).unwrap()).unwrap();
        assert_eq!(again.notes[0].subjective.as_deref(), Some("S"));
        assert_eq!(again.notes[0].objective.as_deref(), Some("O"));

        // SignedNote as it stood before step 14.
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct EarlierNote {
            history: String,
            assessment: String,
            plan: String,
        }
        #[derive(Deserialize)]
        struct EarlierChart {
            notes: Vec<EarlierNote>,
        }
        let earlier: EarlierChart = serde_json::from_str(new).unwrap();
        assert_eq!(earlier.notes[0].history, "Subjective\nS\n\nObjective\nO");
        assert_eq!(
            (
                earlier.notes[0].assessment.as_str(),
                earlier.notes[0].plan.as_str()
            ),
            ("A", "P")
        );
    }
}
