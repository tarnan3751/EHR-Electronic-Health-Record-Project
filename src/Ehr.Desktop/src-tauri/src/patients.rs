//! The Patients view (frontend/js/patients/): the clinician's panel, a search across the clinic, and a chart on the
//! panel, read-only, as the web's patient pages show them (Areas/Clinical/Pages/Patients). It reads them through the
//! patients API (src/Ehr.Web/Api/Desktop/DesktopPatientsApi.cs, docs/apis.md) with the shared request (sync/request.rs),
//! and keeps what it answers in the encrypted store (ehr_desktop::charts) to show when no server answers. The server
//! stays the judge of who may read what, and records every read.
//!
//! - Every read here is one the person asked for: opening the view, opening a chart, a search, or Refresh (main.rs's
//!   commands). Never the background round (sync.rs): the server records each read per patient.
//! - An answer replaces what is kept when the clinic's own copy gave it (`onprem`, authoritative even after a restore),
//!   or when the cloud's copy gave it at or past the kept copy's write-ahead-log position (charts::replaces);
//!   otherwise the kept copy, newer, stays, and the person is told. A watermark decides nothing.
//! - A chart the server refuses goes only when the refusal names a copy that would replace the kept one by the same
//!   rule: a lagging copy's refusal, or one that names no copy, leaves it for the clinic's server to settle.
//! - Search results are never kept: a patient off the panel never enters the store. Offline, a search is a filter over
//!   the kept panel list.
//! - What is kept goes through `with_clinician(Some(&token), …)` with the token the request was made with, so a
//!   sign-out and another clinician's sign-in while it was on its way can't file one clinician's chart under another.
//! - The words the page shows are made here, where they're tested; the page puts them in the DOM, with a time from
//!   the clinic's clock where a notice says `{at}`.

use std::sync::Mutex;

use ehr_desktop::charts::{self, Chart, PanelPatient, PanelState};
use reqwest::Url;
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::api::CopyOf;
use crate::asking::{self, Failed, Role};
use crate::rules;
use crate::store::{self, Store};
use crate::sync::request::{Answered, Failure, NO_BODY};
use crate::sync::{self, Sync};

/// Said of a chart whose answer can't be shown, beside the page's state.
const TRY_REFRESH: &str = "Select Refresh to try again.";

const PANEL: &str = "/api/desktop/patients/panel";
const SEARCH: &str = "/api/desktop/patients/search";
/// As many as the server lists for a search, and as the clinician types (PatientSearchCriteria).
const LIMIT: usize = 50;
const LIVE_LIMIT: usize = 20;
/// As many as the panel lists (PatientSearchCriteria.PanelLimit).
const PANEL_LIMIT: usize = 100;
/// Said when the clinician who asked is no longer the one signed in, as Sync::with_clinician says it.
const SIGNED_IN_SINCE: &str = "Sign in as a clinician to use offline charts.";

/// A patient as the panel and a search list them (ListedPatient in DesktopApiContract.cs).
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Listed {
    id: Uuid,
    family_name: String,
    given_name: String,
    mrn: String,
    birth_date: String,
    on_panel: bool,
}

#[derive(Deserialize)]
struct PatientList {
    patients: Vec<Listed>,
    more: bool,
    copy: CopyOf,
}

#[derive(Deserialize)]
struct ChartAnswer {
    chart: Chart,
    copy: CopyOf,
}

/// Whether an answer from `copy` replaces what is kept: `kept` is None when nothing is, and otherwise the kept copy's
/// position, if it has one (charts::replaces has the rule, and why).
fn replaces(kept: Option<Option<&str>>, copy: &CopyOf) -> bool {
    charts::replaces(kept, &copy.site, copy.position.as_deref())
}

/// Keeps a download of the offline charts for the clinician who asked for it, with the copy and position its headers
/// named, so that the Patients view's next answer for one of its charts is kept over it by `replaces`.
pub fn keep_download(
    sync: &Sync,
    store: &mut Store,
    downloaded: &Answered<Vec<Chart>>,
) -> Result<(), String> {
    let copy = downloaded
        .copy
        .as_ref()
        .map(|copy| (copy.site.as_str(), copy.position.as_deref()));
    sync.with_clinician(Some(&downloaded.token), |owner| {
        store
            .replace_panel_from(owner, &downloaded.value, copy)
            .map_err(Into::into)
    })
}

/// A notice for the page (docs/brand: Notice): its tone, its state words and a sentence. `{at}` in either is a time,
/// `at` in milliseconds since 1970, which the page writes on the clinic's clock.
#[derive(Serialize, Debug, PartialEq, Clone)]
#[serde(rename_all = "camelCase")]
pub struct Notice {
    pub tone: &'static str,
    pub state: String,
    pub text: String,
    pub at: Option<i64>,
}

fn notice(tone: &'static str, state: &str, text: &str, at: Option<i64>) -> Notice {
    Notice {
        tone,
        state: state.to_owned(),
        text: text.to_owned(),
        at,
    }
}

/// A patient in a list: the name as the web lists it ("Family, Given"), the MRN, the date of birth as the staff pages
/// write it, and whether their chart opens here.
#[derive(Serialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Patient {
    pub id: Uuid,
    pub name: String,
    pub mrn: String,
    pub born: String,
    pub on_panel: bool,
}

fn patient(id: Uuid, family: &str, given: &str, mrn: &str, born: &str, on_panel: bool) -> Patient {
    Patient {
        id,
        name: format!("{family}, {given}"),
        mrn: mrn.to_owned(),
        born: plain_date(born),
        on_panel,
    }
}

/// "May 2, 1980", as the staff pages write a date ("MMM d, yyyy"), from "1980-05-02"; anything else as it is.
pub fn plain_date(date: &str) -> String {
    const MONTHS: [&str; 12] = [
        "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec",
    ];
    let month = date
        .get(5..7)
        .and_then(|month| month.parse::<usize>().ok())
        .and_then(|month| MONTHS.get(month.wrapping_sub(1)));
    match (rules::days_of(date.get(..10).unwrap_or(date)), month) {
        (Some(_), Some(month)) => format!(
            "{month} {}, {}",
            date[8..10].trim_start_matches('0'),
            &date[..4]
        ),
        _ => date.to_owned(),
    }
}

/// My patients, from the store.
#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct PanelView {
    pub patients: Vec<Patient>,
    /// Said under the list when more are on the panel than were listed.
    pub more: Option<String>,
    /// Said in place of an empty list.
    pub empty: Option<String>,
    /// What the list is before the server is asked: how old it is, or that none is kept.
    pub notice: Notice,
    /// The clinic's time zone, for `{at}`.
    pub zone: Option<String>,
}

/// What asking the server came to, for the page: what to say, and whether what is kept changed.
#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct Refresh {
    pub notice: Option<Notice>,
    pub zone: Option<String>,
    pub changed: bool,
    /// The server refused it: the chart opens only in the web app.
    pub open_in_browser: bool,
}

/// The panel list kept for the clinician signed in.
pub fn panel(sync: &Sync, store: &Store) -> Result<PanelView, String> {
    sync.with_clinician(None, |owner| {
        let (patients, state) = store.panel_list(owner)?;
        let notice = match &state {
            Some(state) => notice(
                "info",
                "Checking…",
                "Showing the list as of {at}.",
                Some(state.fetched_at),
            ),
            None => notice("info", "Checking…", "", None),
        };
        Ok(PanelView {
            empty: (state.is_some() && patients.is_empty()).then(|| "No patients.".to_owned()),
            more: state
                .as_ref()
                .filter(|state| state.more)
                .map(|_| format!("Showing the first {PANEL_LIMIT}. Search to find the others.")),
            patients: patients
                .iter()
                .map(|p| {
                    patient(
                        p.id,
                        &p.family_name,
                        &p.given_name,
                        &p.mrn,
                        &p.birth_date,
                        true,
                    )
                })
                .collect(),
            notice,
            zone: store.clinic_zone(owner)?,
        })
    })
}

/// Asks the server for the panel and keeps it, as `replaces` allows, pruning the charts kept from this view whose
/// patient it no longer lists (charts::replace_panel_list).
pub async fn refresh_panel(sync: &Sync, store: &Mutex<Store>) -> Result<Refresh, String> {
    let asked = sync.get::<PatientList>("list your patients", PANEL).await;
    let mut db = store::lock(store);
    let answered = match asked {
        Ok(answered) => answered,
        Err(failure) => {
            return sync.with_clinician(None, |owner| {
                let (_, state) = db.panel_list(owner)?;
                let at = state.map(|state| state.fetched_at);
                Ok(Refresh {
                    notice: Some(match failure {
                        Failure::Unreachable(_) => match at {
                            Some(at) => notice(
                                "warning",
                                "Offline.",
                                "Showing the list as of {at}.",
                                Some(at),
                            ),
                            None => notice("warning", "Offline.", "No saved list.", None),
                        },
                        Failure::Stopped(words) => return Err(words),
                        failure => notice("danger", "", &String::from(failure), None),
                    }),
                    zone: db.clinic_zone(owner)?,
                    changed: false,
                    open_in_browser: false,
                })
            });
        }
    };
    let list = answered.value;
    sync.with_clinician(Some(&answered.token), |owner| {
        let (_, kept) = db.panel_list(owner)?;
        let zone = db.clinic_zone(owner)?;
        if !replaces(
            kept.as_ref().map(|kept| kept.position.as_deref()),
            &list.copy,
        ) {
            return Ok(Refresh {
                notice: Some(kept_newer("list", kept.map(|kept| kept.fetched_at))),
                zone,
                changed: false,
                open_in_browser: false,
            });
        }
        let patients: Vec<PanelPatient> = list
            .patients
            .into_iter()
            .map(|p| PanelPatient {
                id: p.id,
                family_name: p.family_name,
                given_name: p.given_name,
                mrn: p.mrn,
                birth_date: p.birth_date,
            })
            .collect();
        let state = PanelState {
            fetched_at: charts::now_millis(),
            watermark: list.copy.watermark,
            site: list.copy.site,
            position: list.copy.position,
            more: list.more,
        };
        db.replace_panel_list(owner, &patients, &state)?;
        Ok(Refresh {
            notice: None,
            zone,
            changed: true,
            open_in_browser: false,
        })
    })
}

/// Said when a copy that lags answered, and what is kept is newer: `what` is "list" or "chart".
fn kept_newer(what: &str, at: Option<i64>) -> Notice {
    let text = match at {
        Some(_) => format!("Showing the {what} as of {{at}}."),
        None => format!("Showing the {what} already downloaded."),
    };
    notice("info", "Not refreshed.", &text, at)
}

/// A search's results, or why there are none.
#[derive(Serialize, Debug, Default)]
#[serde(rename_all = "camelCase")]
pub struct Found {
    /// Whether a search ran: then `patients` are its results, under "Search results".
    pub searched: bool,
    pub patients: Vec<Patient>,
    /// Some are off the panel: "Restricted" is explained above the list.
    pub restricted: bool,
    pub more: Option<String>,
    pub empty: Option<String>,
    /// Why the search can't run as given, to correct.
    pub problems: Vec<String>,
    /// As the clinician types with every field empty: what to type.
    pub hint: Option<String>,
    /// Offline: the results are the saved panel's.
    pub notice: Option<Notice>,
}

/// A search by `name`, `birthdate` and `mrn`, as submitted, or as the clinician types (`live`). Criteria that can't be
/// searched are refused here (rules::search_criteria) and nothing is sent. Nothing found is kept.
pub async fn search(
    sync: &Sync,
    store: &Mutex<Store>,
    name: &str,
    birthdate: &str,
    mrn: &str,
    live: bool,
) -> Result<Found, String> {
    let criteria = match rules::search_criteria(name, birthdate, mrn, rules::days_today()) {
        Ok(criteria) => criteria,
        // As the clinician types, fields emptied list nobody, as the web's search does.
        Err(problems) if live && problems.iter().any(|(field, _)| *field == "criteria") => {
            return Ok(Found {
                hint: Some(rules::NOTHING_TO_SEARCH.to_owned()),
                ..Found::default()
            });
        }
        Err(problems) => {
            return Ok(Found {
                problems: problems.into_iter().map(|(_, message)| message).collect(),
                ..Found::default()
            });
        }
    };
    let limit = if live { LIVE_LIMIT } else { LIMIT };
    let mut query = Url::parse(&format!("http://server{SEARCH}")).map_err(|e| e.to_string())?;
    {
        let mut pairs = query.query_pairs_mut();
        for (key, value) in [
            ("name", &criteria.name),
            ("birthdate", &criteria.birthdate),
            ("mrn", &criteria.mrn),
        ] {
            if let Some(value) = value {
                pairs.append_pair(key, value);
            }
        }
        pairs.append_pair("live", if live { "true" } else { "false" });
    }
    let path = format!("{}?{}", query.path(), query.query().unwrap_or_default());
    let more = |more: bool| {
        more.then(|| {
            if live {
                "More patients match. Keep typing, or press Enter to see more.".to_owned()
            } else {
                "More patients match. Add more of the name, or a date of birth.".to_owned()
            }
        })
    };
    // Who asked: what is found goes to the page only while they are still the one signed in, as what a refresh keeps
    // goes into the store only for them.
    let asker = sync.with_clinician(None, Ok)?;
    match sync.get::<PatientList>("search", &path).await {
        Ok(answered) => {
            let list = answered.value;
            sync.with_clinician(Some(&answered.token), |_| {
                Ok(found(
                    list.patients
                        .iter()
                        .map(|p| {
                            patient(
                                p.id,
                                &p.family_name,
                                &p.given_name,
                                &p.mrn,
                                &p.birth_date,
                                p.on_panel,
                            )
                        })
                        .collect(),
                    more(list.more),
                    None,
                ))
            })
        }
        Err(Failure::Unreachable(_)) => {
            let db = store::lock(store);
            sync.with_clinician(None, |owner| {
                if owner != asker {
                    return Err(SIGNED_IN_SINCE.to_owned());
                }
                let (saved, _) = db.panel_list(owner)?;
                let mut matching: Vec<Patient> = saved
                    .iter()
                    .filter(|p| matches(p, &criteria))
                    .map(|p| {
                        patient(
                            p.id,
                            &p.family_name,
                            &p.given_name,
                            &p.mrn,
                            &p.birth_date,
                            true,
                        )
                    })
                    .collect();
                let over = matching.len() > limit;
                matching.truncate(limit);
                Ok(found(
                    matching,
                    more(over),
                    Some(notice(
                        "info",
                        "Offline.",
                        "Searching My patients only.",
                        None,
                    )),
                ))
            })
        }
        Err(Failure::Refused {
            problem, fields, ..
        }) => {
            let mut problems: Vec<String> = ["criteria", "name", "birthdate", "mrn"]
                .iter()
                .filter_map(|field| fields.get(*field))
                .flatten()
                .cloned()
                .collect();
            if problems.is_empty() {
                problems.push(problem);
            }
            Ok(Found {
                problems,
                ..Found::default()
            })
        }
        Err(Failure::Stopped(words)) => Err(words),
        Err(failure) => Ok(Found {
            problems: vec![String::from(failure)],
            ..Found::default()
        }),
    }
}

fn found(patients: Vec<Patient>, more: Option<String>, notice: Option<Notice>) -> Found {
    Found {
        searched: true,
        restricted: patients.iter().any(|p| !p.on_panel),
        empty: patients.is_empty().then(|| "No patients match.".to_owned()),
        patients,
        more,
        notice,
        ..Found::default()
    }
}

/// Whether a saved patient matches, as the server's search matches (PhiReader.SearchPatientsAsync): a given or family
/// name that starts with the name, in any case; the date of birth; the MRN exactly.
fn matches(patient: &PanelPatient, criteria: &rules::SearchCriteria) -> bool {
    let starts = |name: &str, with: &str| name.to_lowercase().starts_with(&with.to_lowercase());
    criteria
        .name
        .as_deref()
        .is_none_or(|name| starts(&patient.family_name, name) || starts(&patient.given_name, name))
        && criteria
            .birthdate
            .as_deref()
            .is_none_or(|date| patient.birth_date == date)
        && criteria.mrn.as_deref().is_none_or(|mrn| patient.mrn == mrn)
}

/// One chart, from the store, for the chart screen.
#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct ChartView {
    /// None when it isn't kept here.
    pub chart: Option<Shown>,
    /// What it is before the server is asked: how old the kept copy is, or that the chart is being opened.
    pub notice: Notice,
    pub zone: Option<String>,
}

/// A chart as the chart screen shows it, in the web chart's words (Chart.cshtml, _PatientBanner.cshtml). Times are left
/// as the server sent them, for the page to write on the clinic's clock (`zone`); dates are written here.
#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct Shown {
    pub id: Uuid,
    pub name: String,
    pub mrn: String,
    pub born: String,
    pub gender: String,
    /// The banner's allergies, or, with none listed, what the banner says instead.
    pub chips: Vec<Chip>,
    pub no_chips: Option<Chip>,
    pub allergies: Section,
    pub medications: Section,
    pub diagnoses: Section,
    pub vitals: Vec<VitalItem>,
    pub vitals_empty: Option<String>,
    pub visits: Vec<VisitRow>,
    pub visits_empty: Option<String>,
    pub notes: Vec<NoteView>,
    pub notes_empty: Option<String>,
    /// "N items are not shown.", when the server left some out.
    pub sensitive: Option<String>,
}

/// An allergy in the banner: "High risk: Penicillin: hives", or what the banner says with none listed.
#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct Chip {
    pub prefix: Option<String>,
    pub main: String,
    pub detail: Option<String>,
    /// "high" for a high-risk allergy, "none" for no allergy information.
    pub kind: Option<&'static str>,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct Section {
    pub items: Vec<Item>,
    pub empty: Option<String>,
}

/// One entry: its name in bold, then what follows it, then a tag.
#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct Item {
    pub main: String,
    pub detail: Option<String>,
    pub tag: Option<String>,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct VitalItem {
    pub name: String,
    /// The value and unit as the server formatted them: "126/80 mmHg".
    pub value: String,
    pub flags: Vec<String>,
    /// "up" or "down", the shape the page shows, and the words for a screen reader.
    pub direction: Option<String>,
    pub direction_words: Option<String>,
    pub taken_at: String,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct VisitRow {
    pub period_start: String,
    pub reason: Option<String>,
    pub blood_pressure: Option<String>,
    pub heart_rate: Option<String>,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct NoteView {
    pub signed_at: String,
    pub signer: String,
    /// " · 2 addenda", after the summary's time and signer.
    pub addenda_count: Option<String>,
    pub parts: Vec<Part>,
    pub addenda: Vec<AddendumView>,
    pub sensitive_addenda: Option<String>,
}

#[derive(Serialize, Debug)]
pub struct Part {
    pub title: String,
    pub text: String,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct AddendumView {
    /// "Addendum · Dr. Example", or "Addendum by Dr. Colleague, not the note's author"; the page adds the time.
    pub label: String,
    pub signed_at: String,
    pub text: String,
}

/// The chart kept for `patient`, with when it was fetched; or that it isn't kept.
pub fn chart(sync: &Sync, store: &Store, patient: Uuid) -> Result<ChartView, String> {
    sync.with_clinician(None, |owner| {
        let kept = store.stored_chart(owner, patient)?;
        let (listed, _) = store.panel_list(owner)?;
        let listed = listed.iter().find(|p| p.id == patient);
        let zone = kept
            .as_ref()
            .and_then(|kept| kept.chart.clinic_time_zone.clone())
            .or(store.clinic_zone(owner)?);
        Ok(match kept {
            Some(kept) => ChartView {
                notice: as_of(kept.fetched_at, "info", "Checking…"),
                chart: Some(shown(&kept.chart, listed)),
                zone,
            },
            None => ChartView {
                chart: None,
                notice: notice("info", "Opening…", "", None),
                zone,
            },
        })
    })
}

/// `state`, then which chart is shown: "Showing the chart as of {at}.", or for a chart downloaded before its time was
/// kept, "Showing an older chart.".
fn as_of(at: Option<i64>, tone: &'static str, state: &str) -> Notice {
    let text = match at {
        Some(_) => "Showing the chart as of {at}.",
        None => "Showing an older chart.",
    };
    notice(tone, state, text, at)
}

fn shown(chart: &Chart, listed: Option<&PanelPatient>) -> Shown {
    let high = |criticality: &Option<String>| criticality.as_deref() == Some("high");
    let chips = chart
        .allergies
        .iter()
        .map(|a| Chip {
            prefix: high(&a.criticality).then(|| "High risk:".to_owned()),
            main: a.display.clone(),
            detail: a.reaction.clone(),
            kind: high(&a.criticality).then_some("high"),
        })
        .collect::<Vec<_>>();
    let none_known = chart.allergy_status.as_deref() == Some("none-known");
    let no_chips = chips.is_empty().then(|| Chip {
        prefix: None,
        main: if none_known {
            "No known allergies".to_owned()
        } else {
            "No allergy information recorded".to_owned()
        },
        detail: None,
        kind: (!none_known).then_some("none"),
    });
    let section = |items: Vec<Item>, empty: &str| Section {
        empty: items.is_empty().then(|| empty.to_owned()),
        items,
    };
    let sensitive = chart.sensitive_not_kept;
    Shown {
        id: chart.id,
        name: listed.map_or_else(
            || chart.name.clone(),
            |p| format!("{}, {}", p.family_name, p.given_name),
        ),
        mrn: chart.mrn.clone(),
        born: plain_date(&chart.birth_date),
        gender: chart.gender.clone(),
        chips,
        no_chips,
        allergies: section(
            chart
                .allergies
                .iter()
                .map(|a| Item {
                    main: a.display.clone(),
                    detail: a.reaction.clone(),
                    tag: high(&a.criticality).then(|| "High risk".to_owned()),
                })
                .collect(),
            if none_known {
                "No known allergies."
            } else {
                "No allergy information recorded."
            },
        ),
        medications: section(
            chart
                .medications
                .iter()
                .map(|m| Item {
                    main: m.display.clone(),
                    detail: m.dosage.clone(),
                    tag: None,
                })
                .collect(),
            "No active medications.",
        ),
        diagnoses: section(
            chart
                .conditions
                .iter()
                .map(|c| Item {
                    main: c.display.clone(),
                    detail: c
                        .onset_date
                        .as_deref()
                        .map(|onset| format!("since {}", plain_date(onset))),
                    tag: None,
                })
                .collect(),
            "No active diagnoses.",
        ),
        vitals: chart
            .latest_vitals
            .iter()
            .flatten()
            .map(|v| VitalItem {
                name: v.display.clone(),
                value: match &v.unit {
                    Some(unit) if !unit.is_empty() => format!("{} {unit}", v.shown),
                    _ => v.shown.clone(),
                },
                flags: v.flags.clone(),
                direction: v.direction.clone(),
                direction_words: v
                    .direction
                    .as_ref()
                    .map(|direction| match &v.previous_shown {
                        Some(previous) => format!("{direction} from {previous}"),
                        None => direction.clone(),
                    }),
                taken_at: v.taken_at.clone(),
            })
            .collect(),
        vitals_empty: match &chart.latest_vitals {
            Some(vitals) if vitals.is_empty() => Some("No vital signs.".to_owned()),
            Some(_) => None,
            None => Some("Not downloaded. Select Refresh to see vital signs.".to_owned()),
        },
        visits: chart
            .visits
            .iter()
            .map(|v| VisitRow {
                period_start: v.period_start.clone(),
                reason: v.reason.clone(),
                blood_pressure: v
                    .systolic_mm_hg
                    .zip(v.diastolic_mm_hg)
                    .map(|(systolic, diastolic)| format!("{systolic}/{diastolic} mmHg")),
                heart_rate: v.heart_rate_per_minute.map(|rate| format!("{rate}/min")),
            })
            .collect(),
        visits_empty: chart.visits.is_empty().then(|| "No visits.".to_owned()),
        notes: chart.notes.iter().map(note).collect(),
        notes_empty: chart
            .notes
            .is_empty()
            .then(|| "No signed notes.".to_owned()),
        sensitive: (sensitive > 0).then(|| {
            if sensitive == 1 {
                "1 item is not shown.".to_owned()
            } else {
                format!("{sensitive} items are not shown.")
            }
        }),
    }
}

/// A signed note, read-only, in its sections, each addendum after it in the order signed: a note signed in four
/// sections in them, one signed before in History, Assessment and Plan.
fn note(note: &charts::SignedNote) -> NoteView {
    let part = |title: &str, text: &str| Part {
        title: title.to_owned(),
        text: text.to_owned(),
    };
    let mut parts = match &note.subjective {
        Some(subjective) => vec![
            part("Subjective", subjective),
            part("Objective", note.objective.as_deref().unwrap_or_default()),
        ],
        None => vec![part("History", &note.history)],
    };
    parts.push(part("Assessment", &note.assessment));
    parts.push(part("Plan", &note.plan));
    let count = note.addenda.len();
    let hidden = note.sensitive_addenda_not_kept;
    NoteView {
        signed_at: note.signed_at.clone(),
        signer: note.signer.clone(),
        addenda_count: (count > 0).then(|| {
            format!(
                "{count} {}",
                if count == 1 { "addendum" } else { "addenda" }
            )
        }),
        parts,
        addenda: note
            .addenda
            .iter()
            .map(|a| AddendumView {
                label: if a.not_note_author {
                    format!("Addendum by {}, not the note's author", a.author)
                } else {
                    format!("Addendum · {}", a.author)
                },
                signed_at: a.signed_at.clone(),
                text: a.text.clone(),
            })
            .collect(),
        sensitive_addenda: (hidden > 0).then(|| {
            format!(
                "{hidden} {} not shown.",
                if hidden == 1 {
                    "addendum is"
                } else {
                    "addenda are"
                }
            )
        }),
    }
}

/// Asks the server for `patient`'s chart and keeps it, as `replaces` allows. Refused (no longer on the panel) by a copy
/// that would replace the kept one, the kept copy goes, its unsent drafts staying (charts::remove_chart); refused by
/// any other, it stays.
pub async fn refresh_chart(
    sync: &Sync,
    store: &Mutex<Store>,
    patient: Uuid,
) -> Result<Refresh, String> {
    // Whose chart this is: a refusal removes it only for them.
    let asker = sync.with_clinician(None, Ok)?;
    let asked = sync
        .get::<ChartAnswer>(
            "open this chart",
            &format!("/api/desktop/patients/{patient}/chart"),
        )
        .await;
    let db = store::lock(store);
    let answered = match asked {
        Ok(answered) => answered,
        Err(failure) => {
            return sync.with_clinician(None, |owner| {
                let kept = (owner == asker)
                    .then(|| db.stored_chart(owner, patient))
                    .transpose()?
                    .flatten();
                let zone = kept
                    .as_ref()
                    .and_then(|kept| kept.chart.clinic_time_zone.clone());
                let at = kept.as_ref().and_then(|kept| kept.fetched_at);
                let notice = match failure {
                    Failure::Unreachable(_) if kept.is_some() => as_of(at, "warning", "Offline."),
                    Failure::Unreachable(_) => {
                        notice("warning", "Offline.", "This chart isn't downloaded.", None)
                    }
                    Failure::Refused {
                        status: 403,
                        problem,
                        copy,
                        ..
                    } => {
                        // Only a refusal from a copy whose answer would replace the kept chart's removes it: the
                        // clinic's, or the cloud's at or past the kept copy's position. A lagging replica's refusal
                        // may be of a patient added to the panel since, and one that names no copy (an authorization
                        // policy's, or an older server's) says nothing of which copy refused: the chart, and the
                        // unsent drafts it shows, stay for the clinic's server to settle.
                        let removed = kept.as_ref().is_some_and(|kept| {
                            copy.as_ref()
                                .is_some_and(|copy| replaces(Some(kept.position.as_deref()), copy))
                        });
                        if removed {
                            db.remove_chart(owner, patient)?;
                        }
                        // With the kept chart still on screen, the words say it wasn't refreshed, not that it
                        // isn't open.
                        let state = if kept.is_some() && !removed {
                            "Not refreshed."
                        } else {
                            "Not opened."
                        };
                        return Ok(Refresh {
                            notice: Some(notice("danger", state, &problem, None)),
                            zone,
                            changed: removed,
                            open_in_browser: true,
                        });
                    }
                    Failure::Stopped(words) => return Err(words),
                    failure => notice("danger", "", &String::from(failure), None),
                };
                Ok(Refresh {
                    notice: Some(notice),
                    zone,
                    changed: false,
                    open_in_browser: false,
                })
            });
        }
    };
    let ChartAnswer { chart, copy } = answered.value;
    sync.with_clinician(Some(&answered.token), |owner| {
        if chart.id != patient {
            sync::detail("open this chart", "the answer was for another patient");
            return Err(TRY_REFRESH.to_owned());
        }
        let kept = db.stored_chart(owner, patient)?;
        let zone = chart.clinic_time_zone.clone();
        if !replaces(kept.as_ref().map(|kept| kept.position.as_deref()), &copy) {
            return Ok(Refresh {
                notice: Some(kept_newer("chart", kept.and_then(|kept| kept.fetched_at))),
                zone,
                changed: false,
                open_in_browser: false,
            });
        }
        db.keep_chart(
            owner,
            &chart,
            charts::now_millis(),
            (&copy.site, &copy.watermark, copy.position.as_deref()),
        )?;
        Ok(Refresh {
            notice: Some(notice("success", "Up to date.", "", None)),
            zone,
            changed: true,
            open_in_browser: false,
        })
    })
}

// Emergency access ("Break the glass") and the panel's changes, from the chart (DesktopPatientsApi's emergency-access,
// chart?emergencyAccess=true, assign and unassign routes). A chart open only under emergency access is shown and never
// kept: it is held here, in memory, for the one open of the one chart the page asked for (`open`, the page's count of
// its opens), and never reaches the store, nor the offline charts.
// - It is asked of the server once per open (`emergency_chart`); an answer for an open since closed or replaced is not
//   held. Nothing here asks again on its own.
// - It is dropped when the chart closes (`forget_held`), at the lock and at a sign-out (main.rs's lock loop, lock_now,
//   sign_out and every command refused under the lock), and once the access's end passes by this computer's clock
//   (`held_chart`, `forget_held_unless`). An answer whose end has already passed by this clock is never held: the page
//   says the clocks disagree, and asks nothing again until the person does.
// - Only a patient refused as not open is asked for this way: a chart on the panel is never requested with
//   emergencyAccess=true (the page asks plainly first).

/// Starting emergency access: the reason, as the web's Reason page asks for it.
#[derive(Serialize)]
struct EmergencyReason<'a> {
    reason: &'a str,
}

/// Emergency access started: until when (UTC, as the server wrote it), and the clinic's time zone to write it in.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct EmergencyStarted {
    pub until: String,
    pub clinic_time_zone: String,
}

#[derive(Deserialize, Serialize, Debug, Clone, PartialEq)]
pub struct EmergencyUntil {
    pub until: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct EmergencyChartAnswer {
    chart: NamedChart,
    emergency_access: Option<EmergencyUntil>,
}

/// The chart as the patients API sends it, with the family and given names apart, which the panel's charts are named by
/// ("Family, Given"), so the patient's name reads the same under emergency access as on the panel.
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct NamedChart {
    #[serde(flatten)]
    chart: Chart,
    family_name: Option<String>,
    given_name: Option<String>,
}

/// The patient as the panel would list them, for the chart's name, when the server named them apart.
fn as_listed(chart: &Chart, family: Option<String>, given: Option<String>) -> Option<PanelPatient> {
    Some(PanelPatient {
        id: chart.id,
        family_name: family?,
        given_name: given?,
        mrn: chart.mrn.clone(),
        birth_date: chart.birth_date.clone(),
    })
}

/// After "Add to my patients" or "Remove from my patients": whether the patient is on the panel now, and, off it, the
/// emergency access still in force.
#[derive(Serialize, Deserialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct PanelChange {
    pub on_panel: bool,
    pub emergency_access: Option<EmergencyUntil>,
    /// Set here, never by the server: the change was made, but the kept copy of the chart couldn't be removed from this
    /// computer (it goes when the chart is next refused).
    #[serde(default)]
    pub kept_copy_problem: Option<String>,
}

/// A chart under emergency access as the chart screen shows it: the chart, until when the access lasts (and that
/// moment in milliseconds since 1970, for the page's own timer), and the clinic's time zone. `on_panel`: the patient
/// turned out to be on the panel, so the chart opens as a panel chart and nothing is held. `clock_disagrees`: the
/// server says an access is in force whose end this computer's clock has passed: nothing is held or shown.
#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct EmergencyChart {
    pub chart: Option<Shown>,
    pub until: Option<String>,
    pub until_millis: Option<i64>,
    pub zone: Option<String>,
    pub on_panel: bool,
    pub clock_disagrees: bool,
}

/// The one chart held: whose session asked, whose chart, and until when.
struct Held {
    token: String,
    patient: Uuid,
    chart: Chart,
    listed: Option<PanelPatient>,
    until: String,
    until_millis: i64,
}

/// What is held, and the one open an answer may still be held for. The app's own, kept beside its session by the sync
/// client (Sync::emergency), so two apps (as the tests make) never share it.
#[derive(Default)]
pub struct Emergency {
    wanted: Option<(Uuid, u64)>,
    held: Option<Held>,
}

fn emergency(sync: &Sync) -> std::sync::MutexGuard<'_, Emergency> {
    sync.emergency()
}

/// Drops the chart held, and any answer on its way: the chart closed, the window locked, or the clinician signed out.
pub fn forget_held(sync: &Sync) {
    let mut emergency = emergency(sync);
    emergency.wanted = None;
    emergency.held = None;
}

/// Whether a chart is held, for the tests.
#[cfg(test)]
pub fn holds_a_chart(sync: &Sync) -> bool {
    emergency(sync).held.is_some()
}

/// Each second (main.rs's lock loop): drops everything unless the window is open to use, and the chart held once its
/// access ended by this computer's clock.
pub fn forget_held_unless(sync: &Sync, open: bool) {
    if !open {
        forget_held(sync);
        return;
    }
    let mut emergency = emergency(sync);
    if emergency
        .held
        .as_ref()
        .is_some_and(|h| h.until_millis <= charts::now_millis())
    {
        emergency.held = None;
    }
}

fn emergency_view(
    chart: &Chart,
    listed: Option<&PanelPatient>,
    until: &str,
    until_millis: i64,
) -> EmergencyChart {
    EmergencyChart {
        chart: Some(shown(chart, listed)),
        until: Some(until.to_owned()),
        until_millis: Some(until_millis),
        zone: chart.clinic_time_zone.clone(),
        on_panel: false,
        clock_disagrees: false,
    }
}

/// The chart held for `patient`, for a redraw: only for the session that asked, while its access lasts by this
/// computer's clock; otherwise it is dropped, and the page empties the chart.
pub fn held_chart(sync: &Sync, patient: Uuid) -> Option<EmergencyChart> {
    let mut emergency = emergency(sync);
    let keep = emergency.held.as_ref().is_some_and(|h| {
        h.patient == patient
            && sync.still_signed_in_with(&h.token)
            && h.until_millis > charts::now_millis()
    });
    if !keep {
        emergency.held = None;
        return None;
    }
    emergency
        .held
        .as_ref()
        .map(|h| emergency_view(&h.chart, h.listed.as_ref(), &h.until, h.until_millis))
}

const PATIENTS: &str = "/api/desktop/patients";

/// "Break the glass": the Reason page's post. Its rules and words are the server's (a refusal by field, `reason`).
pub async fn start_emergency_access(
    sync: &Sync,
    patient: Uuid,
    reason: &str,
) -> Result<EmergencyStarted, Failed> {
    let path = format!("{PATIENTS}/{patient}/emergency-access");
    asking::post(
        sync,
        Role::Clinician,
        "break the glass",
        &path,
        Some(&EmergencyReason { reason }),
    )
    .await
}

/// Only a clinician's session is sent, as asking.rs's requests: signed out, the sign-in takes over.
fn clinician(sync: &Sync) -> Result<(), Failed> {
    if sync.account().is_none() {
        return Err(Failed::Stopped {
            words: "Sign in to open this chart.".to_owned(),
        });
    }
    if !sync.is_clinician() {
        return Err(Failed::Refused {
            words: asking::NOT_CLINICIAN.to_owned(),
            fields: Default::default(),
        });
    }
    Ok(())
}

/// Asks the server for `patient`'s chart under emergency access, for the page's open `open`, and holds it in place of
/// whatever was held: never the store. Held only while that open is still the one wanted, and only while its access
/// lasts by this computer's clock. Refused (no access in force) as the chart is, with its words.
pub async fn emergency_chart(
    sync: &Sync,
    patient: Uuid,
    open: u64,
) -> Result<EmergencyChart, Failed> {
    clinician(sync)?;
    {
        // Asked again for the chart held (Refresh), the copy shown stays until this answer replaces it; any other
        // chart's goes now.
        let mut emergency = emergency(sync);
        emergency.wanted = Some((patient, open));
        if emergency
            .held
            .as_ref()
            .is_some_and(|h| h.patient != patient)
        {
            emergency.held = None;
        }
    }
    let path = format!("{PATIENTS}/{patient}/chart?emergencyAccess=true");
    let answered = match sync
        .get::<EmergencyChartAnswer>("open this chart", &path)
        .await
    {
        Ok(answered) => answered,
        Err(failure) => {
            // Refused: no access in force now, so nothing of it stays. No answer: the copy held stays, while its
            // access lasts.
            if matches!(failure, Failure::Refused { .. }) {
                forget_held(sync);
            }
            return Err(failure.into());
        }
    };
    let closed = || Failed::Stopped {
        words: "Closed.".to_owned(),
    };
    if !sync.still_signed_in_with(&answered.token) {
        forget_held(sync);
        return Err(Failed::Stopped {
            words: asking::SIGNED_OUT.to_owned(),
        });
    }
    let EmergencyChartAnswer {
        chart:
            NamedChart {
                chart,
                family_name,
                given_name,
            },
        emergency_access,
    } = answered.value;
    let listed = as_listed(&chart, family_name, given_name);
    if chart.id != patient {
        sync::detail("break the glass", "the answer was for another patient");
        return Err(Failed::Problem {
            words: TRY_REFRESH.to_owned(),
        });
    }
    let mut emergency = emergency(sync);
    if emergency.wanted != Some((patient, open)) {
        // Closed, or another chart opened, while it was on its way: nothing is held.
        return Err(closed());
    }
    let Some(EmergencyUntil { until }) = emergency_access else {
        // On the panel after all: the chart is a panel chart, which refresh_chart keeps as any other.
        emergency.wanted = None;
        emergency.held = None;
        return Ok(EmergencyChart {
            chart: None,
            until: None,
            until_millis: None,
            zone: chart.clinic_time_zone,
            on_panel: true,
            clock_disagrees: false,
        });
    };
    let Some(until_millis) = utc_millis(&until) else {
        emergency.wanted = None;
        sync::detail(
            "break the glass",
            &format!("the access's end wasn't understood ({until})"),
        );
        return Err(Failed::Problem {
            words: TRY_REFRESH.to_owned(),
        });
    };
    if until_millis <= charts::now_millis() {
        // In force by the server's clock, over by this one's: never held, never shown.
        emergency.wanted = None;
        emergency.held = None;
        return Ok(EmergencyChart {
            chart: None,
            until: Some(until),
            until_millis: Some(until_millis),
            zone: chart.clinic_time_zone,
            on_panel: false,
            clock_disagrees: true,
        });
    }
    let view = emergency_view(&chart, listed.as_ref(), &until, until_millis);
    emergency.held = Some(Held {
        token: answered.token,
        patient,
        chart,
        listed,
        until,
        until_millis,
    });
    Ok(view)
}

/// "Add to my patients" (`add`) or "Remove from my patients". Once the clinic's server confirms it (writes are always
/// its), whatever was held goes, and after a removal the kept copy of the chart goes too, its unsent drafts staying
/// (charts::remove_chart): the chart is asked for again, as a panel chart or under the access still in force. A change
/// that failed changes nothing here.
pub async fn change_panel(
    sync: &Sync,
    store: &Mutex<Store>,
    patient: Uuid,
    add: bool,
) -> Result<PanelChange, Failed> {
    let (path, doing) = if add {
        (format!("{PATIENTS}/{patient}/assign"), "add to my patients")
    } else {
        (
            format!("{PATIENTS}/{patient}/unassign"),
            "remove from my patients",
        )
    };
    let mut changed =
        asking::post::<(), PanelChange>(sync, Role::Clinician, doing, &path, NO_BODY).await?;
    forget_held(sync);
    if !changed.on_panel {
        // The server made the change: it stands whatever happens here, and a copy that couldn't be removed is said
        // apart from it.
        let db = store::lock(store);
        if let Err(words) = sync.with_clinician(None, |owner| {
            db.remove_chart(owner, patient).map_err(Into::into)
        }) {
            sync::detail(doing, &format!("the chart wasn't removed here ({words})"));
            changed.kept_copy_problem =
                Some("Not removed from this computer. Select Refresh.".to_owned());
        }
    }
    Ok(changed)
}

/// Milliseconds since 1970 of a time as the server writes one ("2026-11-29T13:04:05.1234567+00:00", or with a "Z").
fn utc_millis(text: &str) -> Option<i64> {
    let number = |range: std::ops::Range<usize>| text.get(range)?.parse::<i64>().ok();
    let (year, month, day) = (number(0..4)?, number(5..7)?, number(8..10)?);
    let (hour, minute, second) = (number(11..13)?, number(14..16)?, number(17..19)?);
    if text.get(4..5)? != "-" || text.get(10..11)? != "T" || !(1..=12).contains(&month) {
        return None;
    }
    let rest = text.get(19..)?;
    let fraction_end = rest.find(['Z', '+', '-']).unwrap_or(rest.len());
    let millis = match rest.get(..fraction_end)?.strip_prefix('.') {
        Some(digits) => format!("{digits:0<3}").get(..3)?.parse::<i64>().ok()?,
        None if fraction_end == 0 => 0,
        None => return None,
    };
    let offset = match &rest[fraction_end..] {
        "Z" | "" => 0,
        zone => {
            let sign = if zone.starts_with('-') { -1 } else { 1 };
            let hours = zone.get(1..3)?.parse::<i64>().ok()?;
            let minutes = zone.get(4..6)?.parse::<i64>().ok()?;
            sign * (hours * 60 + minutes) * 60
        }
    };
    // Days from 1970-01-01 to the date (the proleptic Gregorian calendar).
    let (y, m) = if month <= 2 {
        (year - 1, month + 9)
    } else {
        (year, month - 3)
    };
    let era = y.div_euclid(400);
    let of_era = y - era * 400;
    let of_year = (153 * m + 2) / 5 + day - 1;
    let of_cycle = of_era * 365 + of_era / 4 - of_era / 100 + of_year;
    let days = era * 146_097 + of_cycle - 719_468;
    Some(((days * 86_400 + hour * 3_600 + minute * 60 + second - offset) * 1_000) + millis)
}

#[cfg(test)]
mod tests {
    use std::io::Write;
    use std::net::TcpListener;
    use std::sync::{Arc, Mutex as StdMutex};

    use serde_json::{Value, json};

    use super::*;
    use crate::sync::tests::{client_with, credentials, memory_store, offline_session, saved};
    use crate::test_support::{FakeServer, nothing_there, read_request};

    const CLINICIAN: &str = "018f0000-0000-7000-8000-0000000000c1";
    const PATIENT: &str = "018f0000-0000-7000-8000-000000000001";

    fn owner() -> Uuid {
        CLINICIAN.parse().unwrap()
    }

    fn signed_in(servers: &[&str]) -> Sync {
        client_with(servers, &credentials(Some(offline_session())))
    }

    /// A chart as the patients API sends it, for `id`, with a vital sign.
    fn chart_json(id: &str, allergy: &str) -> Value {
        json!({
            "id": id, "name": "Avery Synthetic", "mrn": "SYN0000001", "birthDate": "1980-05-02", "gender": "female",
            "allergies": [{ "display": allergy, "reaction": "Hives", "criticality": "high" }],
            "medications": [{ "display": "Lisinopril 10 mg tablet", "dosage": "1 tablet daily" }],
            "conditions": [{ "display": "Essential hypertension", "onsetDate": "2020-03-01" }],
            "visits": [{ "periodStart": "2026-11-02T15:00:00Z", "reason": "Follow-up", "systolicMmHg": 132,
                "diastolicMmHg": 84, "heartRatePerMinute": 72 }],
            "sensitiveNotKept": 2, "allergyStatus": "listed",
            "notes": [{ "signedAt": "2026-11-02T16:00:00Z", "signer": "Dr. Example", "history": "H", "assessment": "A",
                "plan": "P", "addenda": [{ "signedAt": "2026-11-03T09:00:00Z", "author": "Dr. Colleague", "text": "Synthetic",
                "notNoteAuthor": true }], "sensitiveAddendaNotKept": 0 }],
            "clinicTimeZone": "America/Chicago",
            "latestVitals": [{ "code": "85354-9", "display": "Blood pressure", "shown": "132/84", "unit": "mmHg",
                "takenAt": "2026-11-02T15:05:00Z", "flags": ["High"], "direction": "up", "previousShown": "128/80" }]
        })
    }

    /// A chart answer from a server too old to send a position.
    fn chart_answer(id: &str, allergy: &str, site: &str, watermark: &str) -> String {
        chart_answer_at(id, allergy, copy(site, watermark, None))
    }

    fn chart_answer_at(id: &str, allergy: &str, copy: Value) -> String {
        json!({ "chart": chart_json(id, allergy), "copy": copy }).to_string()
    }

    /// The copy an answer names: with a position, as the server sends it now, or without, as an older one did.
    fn copy(site: &str, watermark: &str, position: Option<&str>) -> Value {
        match position {
            Some(position) => json!({ "site": site, "watermark": watermark, "position": position }),
            None => json!({ "site": site, "watermark": watermark }),
        }
    }

    fn listed(id: &str, family: &str, given: &str, mrn: &str, on_panel: bool) -> Value {
        json!({ "id": id, "familyName": family, "givenName": given, "mrn": mrn, "birthDate": "1980-05-02", "onPanel": on_panel })
    }

    /// A panel answer from a server too old to send a position.
    fn panel_answer(patients: &[Value], site: &str, watermark: &str) -> String {
        panel_answer_at(patients, false, copy(site, watermark, None))
    }

    fn panel_answer_at(patients: &[Value], more: bool, copy: Value) -> String {
        json!({ "patients": patients, "more": more, "copy": copy }).to_string()
    }

    /// Asks a server answering `answer` for the chart, as the person opening it does.
    async fn open_from(store: &StdMutex<Store>, answer: String) -> Refresh {
        let server = FakeServer::start(move |_| (200, answer.clone()));
        refresh_chart(&signed_in(&[&server.url]), store, patient_id())
            .await
            .unwrap()
    }

    fn kept_position(store: &StdMutex<Store>) -> Option<String> {
        store::lock(store)
            .stored_chart(owner(), patient_id())
            .unwrap()
            .unwrap()
            .position
    }

    fn patient_id() -> Uuid {
        PATIENT.parse().unwrap()
    }

    fn kept_allergy(store: &StdMutex<Store>) -> Option<String> {
        store::lock(store)
            .stored_chart(owner(), patient_id())
            .unwrap()
            .map(|kept| kept.chart.allergies[0].display.clone())
    }

    /// Opening a chart asks the server for it, keeps the answer outside the downloaded set, and reads it back from the
    /// store as the chart screen shows it, in the web chart's words.
    #[tokio::test]
    async fn opening_a_chart_stores_the_answer_and_reads_it_back() {
        let server =
            FakeServer::start(|_| (200, chart_answer(PATIENT, "Penicillin", "onprem", "100")));
        let client = signed_in(&[&server.url]);
        let store = memory_store();

        let before = chart(&client, &store::lock(&store), patient_id()).unwrap();
        let refreshed = refresh_chart(&client, &store, patient_id()).await.unwrap();
        let after = chart(&client, &store::lock(&store), patient_id()).unwrap();

        assert!(before.chart.is_none());
        assert_eq!(before.notice.state, "Opening…");
        assert_eq!(
            server.requests()[0].0,
            format!("GET /api/desktop/patients/{PATIENT}/chart")
        );
        assert!(refreshed.changed);
        assert_eq!(refreshed.notice.unwrap().state, "Up to date.");
        let shown = after.chart.unwrap();
        assert_eq!(
            (after.notice.state.as_str(), after.notice.text.as_str()),
            ("Checking…", "Showing the chart as of {at}.")
        );
        assert_eq!(after.zone.as_deref(), Some("America/Chicago"));
        assert_eq!(
            shown.name, "Avery Synthetic",
            "no panel list kept: the chart's name"
        );
        assert_eq!(shown.born, "May 2, 1980");
        assert_eq!(shown.chips[0].prefix.as_deref(), Some("High risk:"));
        assert_eq!(shown.allergies.items[0].tag.as_deref(), Some("High risk"));
        assert_eq!(
            shown.medications.items[0].detail.as_deref(),
            Some("1 tablet daily")
        );
        assert_eq!(
            shown.diagnoses.items[0].detail.as_deref(),
            Some("since Mar 1, 2020")
        );
        assert_eq!(shown.vitals[0].value, "132/84 mmHg");
        assert_eq!(shown.vitals[0].flags, ["High"]);
        assert_eq!(
            shown.vitals[0].direction_words.as_deref(),
            Some("up from 128/80")
        );
        assert_eq!(
            shown.visits[0].blood_pressure.as_deref(),
            Some("132/84 mmHg")
        );
        assert_eq!(shown.visits[0].heart_rate.as_deref(), Some("72/min"));
        assert_eq!(
            shown.notes[0].addenda[0].label,
            "Addendum by Dr. Colleague, not the note's author"
        );
        assert_eq!(shown.sensitive.as_deref(), Some("2 items are not shown."));
        let kept = store::lock(&store)
            .stored_chart(owner(), patient_id())
            .unwrap()
            .unwrap();
        assert!(!kept.downloaded);
        assert_eq!(
            (kept.site.as_deref(), kept.watermark.as_deref()),
            (Some("onprem"), Some("100"))
        );
    }

    /// With no server, a chart kept here is shown, labeled offline with when it was saved.
    #[tokio::test]
    async fn a_stored_chart_is_shown_when_no_server_answers() {
        let server =
            FakeServer::start(|_| (200, chart_answer(PATIENT, "Penicillin", "onprem", "100")));
        let store = memory_store();
        refresh_chart(&signed_in(&[&server.url]), &store, patient_id())
            .await
            .unwrap();
        let offline = signed_in(&[&nothing_there()]);

        let refreshed = refresh_chart(&offline, &store, patient_id()).await.unwrap();

        let notice = refreshed.notice.unwrap();
        assert_eq!(
            (notice.state.as_str(), notice.text.as_str()),
            ("Offline.", "Showing the chart as of {at}.")
        );
        assert!(notice.at.is_some());
        assert!(!refreshed.changed);
        assert!(
            chart(&offline, &store::lock(&store), patient_id())
                .unwrap()
                .chart
                .is_some()
        );
    }

    /// A chart never fetched can't be opened without a server, and says so.
    #[tokio::test]
    async fn a_chart_never_fetched_needs_a_server() {
        let store = memory_store();
        let offline = signed_in(&[&nothing_there()]);

        let refreshed = refresh_chart(&offline, &store, patient_id()).await.unwrap();

        assert_eq!(
            refreshed.notice,
            Some(notice(
                "warning",
                "Offline.",
                "This chart isn't downloaded.",
                None
            ))
        );
        assert!(
            chart(&offline, &store::lock(&store), patient_id())
                .unwrap()
                .chart
                .is_none()
        );
    }

    /// The cloud's copy, a read replica, lags the clinic's: an answer from it at a position behind the kept chart's
    /// (the clinic's position bounds what its answer holds from above, the cloud's from below) leaves the kept chart,
    /// and says it is newer.
    #[tokio::test]
    async fn a_cloud_answer_behind_the_kept_copys_position_does_not_replace_it() {
        let store = memory_store();
        open_from(
            &store,
            chart_answer_at(
                PATIENT,
                "Penicillin",
                copy("onprem", "100", Some("16/B374D848")),
            ),
        )
        .await;

        // Behind in the low half, and behind in the high half with a larger low half.
        for behind in ["16/B374D847", "15/FFFFFFFF"] {
            let refreshed = open_from(
                &store,
                chart_answer_at(PATIENT, "Latex", copy("cloud", "101", Some(behind))),
            )
            .await;
            assert!(!refreshed.changed, "{behind}");
            assert_eq!(
                refreshed.notice.unwrap().state,
                "Not refreshed.",
                "{behind}"
            );
            assert_eq!(kept_allergy(&store).as_deref(), Some("Penicillin"));
            assert_eq!(kept_position(&store).as_deref(), Some("16/B374D848"));
        }
    }

    /// A cloud answer at the kept chart's position, or past it, holds at least what the kept copy holds: it replaces
    /// it, and its position is kept with it.
    #[tokio::test]
    async fn a_cloud_answer_at_or_past_it_does() {
        let store = memory_store();
        open_from(
            &store,
            chart_answer_at(
                PATIENT,
                "Penicillin",
                copy("onprem", "100", Some("16/B374D848")),
            ),
        )
        .await;

        // Their watermarks, smaller than the kept copy's, decide nothing.
        let at = open_from(
            &store,
            chart_answer_at(PATIENT, "Latex", copy("cloud", "50", Some("16/B374D848"))),
        )
        .await;
        assert!(at.changed);
        assert_eq!(kept_allergy(&store).as_deref(), Some("Latex"));

        let past = open_from(
            &store,
            chart_answer_at(PATIENT, "Aspirin", copy("cloud", "40", Some("17/0"))),
        )
        .await;
        assert!(past.changed);
        assert_eq!(kept_allergy(&store).as_deref(), Some("Aspirin"));
        let kept = store::lock(&store)
            .stored_chart(owner(), patient_id())
            .unwrap()
            .unwrap();
        assert_eq!(
            (kept.site.as_deref(), kept.position.as_deref()),
            (Some("cloud"), Some("17/0"))
        );
    }

    /// A watermark is no version: two answers with different data can carry the same one, and an answer behind the
    /// kept copy can carry a larger one. Only the position decides.
    #[tokio::test]
    async fn equal_watermarks_decide_nothing() {
        let store = memory_store();
        open_from(
            &store,
            chart_answer_at(PATIENT, "Penicillin", copy("cloud", "100", Some("0/200"))),
        )
        .await;

        let same_watermark_behind = open_from(
            &store,
            chart_answer_at(PATIENT, "Latex", copy("cloud", "100", Some("0/1FF"))),
        )
        .await;
        assert!(!same_watermark_behind.changed);
        let larger_watermark_behind = open_from(
            &store,
            chart_answer_at(PATIENT, "Latex", copy("cloud", "900", Some("0/1FF"))),
        )
        .await;
        assert!(!larger_watermark_behind.changed);
        assert_eq!(kept_allergy(&store).as_deref(), Some("Penicillin"));

        let smaller_watermark_past = open_from(
            &store,
            chart_answer_at(PATIENT, "Latex", copy("cloud", "1", Some("0/201"))),
        )
        .await;
        assert!(smaller_watermark_past.changed);
        assert_eq!(kept_allergy(&store).as_deref(), Some("Latex"));
    }

    /// A cloud answer from a server too old to send a position can't be ordered against a copy kept with one: it
    /// never replaces it, whatever its watermark, until the clinic's server answers. Between two such servers the
    /// cloud's answer replaces a copy kept with none, as before.
    #[tokio::test]
    async fn an_answer_without_a_position_never_replaces_a_copy_that_has_one() {
        let store = memory_store();
        open_from(
            &store,
            chart_answer_at(PATIENT, "Penicillin", copy("cloud", "100", Some("0/200"))),
        )
        .await;

        let older_server = open_from(&store, chart_answer(PATIENT, "Latex", "cloud", "999")).await;
        assert!(!older_server.changed);
        let older_server = older_server.notice.unwrap();
        assert_eq!(
            (older_server.state.as_str(), older_server.text.as_str()),
            ("Not refreshed.", "Showing the chart as of {at}.")
        );
        assert_eq!(kept_allergy(&store).as_deref(), Some("Penicillin"));

        let clinic = open_from(&store, chart_answer(PATIENT, "Latex", "onprem", "1")).await;
        assert!(clinic.changed, "the clinic's answer always replaces");
        assert_eq!(kept_position(&store), None);
        let legacy = open_from(&store, chart_answer(PATIENT, "Aspirin", "cloud", "1")).await;
        assert!(legacy.changed, "neither has a position");
        assert_eq!(kept_allergy(&store).as_deref(), Some("Aspirin"));
    }

    /// A download keeps the copy and position its answer's headers named with each chart, so that the Patients view's
    /// next answer for it is kept by the same rule: a lagging cloud answer doesn't replace it, one at its position
    /// does. A download from a server that names none keeps none.
    #[tokio::test]
    async fn a_download_keeps_the_position_its_answer_named() {
        let store = memory_store();
        let download = FakeServer::start_with_headers(|_| {
            (
                200,
                json!([chart_json(PATIENT, "Penicillin")]).to_string(),
                "Ehr-Copy-Site: onprem\r\nEhr-Copy-Position: 16/B374D848\r\n".to_owned(),
            )
        });
        let client = signed_in(&[&download.url]);
        let downloaded = client.download_panel().await.unwrap();
        keep_download(&client, &mut store::lock(&store), &downloaded).unwrap();

        let kept = store::lock(&store)
            .stored_chart(owner(), patient_id())
            .unwrap()
            .unwrap();
        assert!(kept.downloaded);
        assert_eq!(
            (kept.site.as_deref(), kept.position.as_deref()),
            (Some("onprem"), Some("16/B374D848"))
        );
        let lagging = open_from(
            &store,
            chart_answer_at(PATIENT, "Latex", copy("cloud", "100", Some("16/B374D000"))),
        )
        .await;
        assert!(!lagging.changed);
        assert_eq!(kept_allergy(&store).as_deref(), Some("Penicillin"));
        let caught_up = open_from(
            &store,
            chart_answer_at(PATIENT, "Latex", copy("cloud", "100", Some("16/B374D848"))),
        )
        .await;
        assert!(caught_up.changed);
        assert_eq!(kept_allergy(&store).as_deref(), Some("Latex"));

        let older =
            FakeServer::start(|_| (200, json!([chart_json(PATIENT, "Aspirin")]).to_string()));
        let client = signed_in(&[&older.url]);
        let downloaded = client.download_panel().await.unwrap();
        keep_download(&client, &mut store::lock(&store), &downloaded).unwrap();
        let kept = store::lock(&store)
            .stored_chart(owner(), patient_id())
            .unwrap()
            .unwrap();
        assert_eq!((kept.site, kept.position), (None, None));
    }

    /// The clinic's own copy is authoritative, even after a restore leaves its watermark lower: its answer always
    /// replaces the chart.
    #[tokio::test]
    async fn the_clinics_answer_replaces_the_chart_whatever_its_watermark() {
        let store = memory_store();
        let cloud =
            FakeServer::start(|_| (200, chart_answer(PATIENT, "Penicillin", "cloud", "500")));
        refresh_chart(&signed_in(&[&cloud.url]), &store, patient_id())
            .await
            .unwrap();

        let restored = FakeServer::start(|_| (200, chart_answer(PATIENT, "Latex", "onprem", "7")));
        let refreshed = refresh_chart(&signed_in(&[&restored.url]), &store, patient_id())
            .await
            .unwrap();

        assert!(refreshed.changed);
        assert_eq!(kept_allergy(&store).as_deref(), Some("Latex"));
        let kept = store::lock(&store)
            .stored_chart(owner(), patient_id())
            .unwrap()
            .unwrap();
        assert_eq!(kept.watermark.as_deref(), Some("7"));
    }

    const NOT_ON_PANEL: &str = "Not one of your patients.";

    /// A downloaded chart, kept at `position` as the clinic's server named it, with an unsent draft.
    fn downloaded_with_a_draft(position: Option<&str>) -> StdMutex<Store> {
        let store = memory_store();
        let mut db = store::lock(&store);
        db.replace_panel_from(
            owner(),
            &[serde_json::from_value(chart_json(PATIENT, "Penicillin")).unwrap()],
            Some(("onprem", position)),
        )
        .unwrap();
        db.save_clinical_draft(owner(), patient_id(), "Synthetic draft")
            .unwrap();
        drop(db);
        store
    }

    /// Refuses the chart, its body `body`.
    async fn refused_by(store: &StdMutex<Store>, body: Value) -> Refresh {
        let refuses = FakeServer::start(move |_| (403, body.to_string()));
        refresh_chart(&signed_in(&[&refuses.url]), store, patient_id())
            .await
            .unwrap()
    }

    /// A chart downloaded with "Download my charts" holds no vital signs, and says so; once the patients API has
    /// answered for it ("Up to date."), the chart shows that answer's: "No vital signs." for a patient with none (the
    /// server sends an empty list), the list for one with some. Never "Not downloaded" after an answer.
    #[tokio::test]
    async fn a_downloaded_chart_shows_the_vital_signs_of_the_answer_that_replaced_it() {
        for (vitals, words) in [
            (json!([]), Some("No vital signs.")),
            (
                chart_json(PATIENT, "Penicillin")["latestVitals"].clone(),
                None,
            ),
        ] {
            let store = memory_store();
            let mut downloaded = chart_json(PATIENT, "Penicillin");
            downloaded.as_object_mut().unwrap().remove("latestVitals");
            store::lock(&store)
                .replace_panel_from(
                    owner(),
                    &[serde_json::from_value(downloaded).unwrap()],
                    Some(("onprem", Some("0/100"))),
                )
                .unwrap();
            let client = signed_in(&[&nothing_there()]);
            let saved = chart(&client, &store::lock(&store), patient_id()).unwrap();
            assert_eq!(
                saved.chart.unwrap().vitals_empty.as_deref(),
                Some("Not downloaded. Select Refresh to see vital signs.")
            );

            let mut answered = chart_json(PATIENT, "Penicillin");
            answered["latestVitals"] = vitals.clone();
            let answer = json!({ "chart": answered, "copy": copy("onprem", "7", Some("0/200")) })
                .to_string();
            let refreshed = open_from(&store, answer).await;

            assert_eq!(refreshed.notice.unwrap().state, "Up to date.", "{vitals}");
            let shown = chart(&client, &store::lock(&store), patient_id())
                .unwrap()
                .chart
                .unwrap();
            assert_eq!(shown.vitals_empty.as_deref(), words, "{vitals}");
            assert_eq!(
                shown.vitals.len(),
                vitals.as_array().unwrap().len(),
                "{vitals}"
            );
            let kept = store::lock(&store)
                .stored_chart(owner(), patient_id())
                .unwrap()
                .unwrap();
            assert!(kept.downloaded, "still in the downloaded set");
        }
    }

    /// The clinic's own server refusing a chart (no longer on the panel) is authoritative: the chart is removed from
    /// this computer, downloaded or not, its unsent drafts kept, and the server's words are shown with the way to the
    /// web app.
    #[tokio::test]
    async fn the_clinics_refusal_removes_the_chart_and_keeps_its_unsent_drafts() {
        let store = downloaded_with_a_draft(Some("16/B374D848"));

        let refreshed = refused_by(
            &store,
            json!({ "problem": NOT_ON_PANEL, "code": "not-on-panel", "copy": copy("onprem", "1", Some("0/1")) }),
        )
        .await;

        assert_eq!(
            refreshed.notice,
            Some(notice("danger", "Not opened.", NOT_ON_PANEL, None))
        );
        assert!(refreshed.open_in_browser);
        assert!(refreshed.changed);
        let db = store::lock(&store);
        assert!(db.stored_chart(owner(), patient_id()).unwrap().is_none());
        assert_eq!(db.clinical_waiting(owner()).unwrap(), 1, "the draft stays");
    }

    /// A lagging replica's refusal may be of a patient added to the panel since: from a cloud copy behind the kept
    /// chart's position, or one that names no position while the kept chart has one, it removes nothing. The words are
    /// shown, and the chart and its unsent draft stay. A cloud refusal at or past the kept position removes it.
    #[tokio::test]
    async fn a_refusal_from_a_copy_that_is_behind_removes_nothing() {
        let store = downloaded_with_a_draft(Some("16/B374D848"));

        for copy in [
            copy("cloud", "999", Some("16/B374D847")),
            copy("cloud", "999", None),
        ] {
            let refreshed = refused_by(
                &store,
                json!({ "problem": NOT_ON_PANEL, "copy": copy.clone() }),
            )
            .await;
            assert_eq!(
                refreshed.notice,
                Some(notice("danger", "Not refreshed.", NOT_ON_PANEL, None)),
                "{copy}"
            );
            assert!(refreshed.open_in_browser, "{copy}");
            assert!(!refreshed.changed, "{copy}");
            let db = store::lock(&store);
            let kept = db.stored_chart(owner(), patient_id()).unwrap().unwrap();
            assert!(kept.downloaded, "{copy}");
            assert_eq!(db.clinical_waiting(owner()).unwrap(), 1, "{copy}");
        }

        let caught_up = refused_by(
            &store,
            json!({ "problem": NOT_ON_PANEL, "copy": copy("cloud", "1", Some("16/B374D848")) }),
        )
        .await;
        assert!(caught_up.changed);
        assert!(
            store::lock(&store)
                .stored_chart(owner(), patient_id())
                .unwrap()
                .is_none()
        );
    }

    /// A refusal that names no copy, an authorization policy's or an older server's, says nothing of which copy
    /// refused: it removes nothing, even a chart kept with no position, and its words are shown.
    #[tokio::test]
    async fn a_refusal_without_a_copy_removes_nothing() {
        for position in [Some("16/B374D848"), None] {
            let store = downloaded_with_a_draft(position);

            let refreshed = refused_by(&store, json!({ "problem": NOT_ON_PANEL })).await;

            assert_eq!(
                refreshed.notice,
                Some(notice("danger", "Not refreshed.", NOT_ON_PANEL, None))
            );
            assert!(refreshed.open_in_browser);
            assert!(!refreshed.changed);
            let db = store::lock(&store);
            assert!(db.stored_chart(owner(), patient_id()).unwrap().is_some());
            assert_eq!(db.clinical_waiting(owner()).unwrap(), 1);
        }
    }

    /// A search's results, on the panel and off it, are shown and never kept: the store holds nothing it didn't
    /// before.
    #[tokio::test]
    async fn search_results_never_reach_the_store() {
        let off = "018f0000-0000-7000-8000-000000000099";
        let server = FakeServer::start(move |_| {
            (
                200,
                panel_answer(
                    &[
                        listed(PATIENT, "Synthetic", "Avery", "SYN0000001", true),
                        listed(off, "Synthetic", "Blake", "SYN0049999", false),
                    ],
                    "onprem",
                    "100",
                ),
            )
        });
        let client = signed_in(&[&server.url]);
        let store = memory_store();

        let found = search(&client, &store, " Synth ", "", "", true)
            .await
            .unwrap();

        assert_eq!(
            server.requests()[0].0,
            "GET /api/desktop/patients/search?name=Synth&live=true"
        );
        assert!(found.searched && found.restricted);
        assert_eq!(found.patients[1].name, "Synthetic, Blake");
        assert!(!found.patients[1].on_panel);
        let db = store::lock(&store);
        assert_eq!(db.panel_list(owner()).unwrap(), (vec![], None));
        assert!(
            db.stored_chart(owner(), off.parse().unwrap())
                .unwrap()
                .is_none()
        );
        assert!(db.clinic_zone(owner()).unwrap().is_none());
    }

    /// With no server, a search is a filter over the saved panel, by the server's rules, labeled so.
    #[tokio::test]
    async fn offline_search_filters_the_saved_panel() {
        let store = memory_store();
        let second = "018f0000-0000-7000-8000-000000000002";
        let server = FakeServer::start(move |_| {
            (
                200,
                panel_answer(
                    &[
                        listed(PATIENT, "Synthetic", "Avery", "SYN0000001", true),
                        listed(second, "Example", "Synthia", "SYN0000002", true),
                    ],
                    "onprem",
                    "100",
                ),
            )
        });
        refresh_panel(&signed_in(&[&server.url]), &store)
            .await
            .unwrap();
        let offline = signed_in(&[&nothing_there()]);

        let by_name = search(&offline, &store, "synth", "", "", true)
            .await
            .unwrap();
        let by_mrn = search(&offline, &store, "", "", "SYN0000002", false)
            .await
            .unwrap();
        let none = search(&offline, &store, "", "1999-01-01", "", false)
            .await
            .unwrap();

        assert_eq!(
            by_name.patients.len(),
            2,
            "family or given name, in any case"
        );
        assert_eq!(
            by_name.notice,
            Some(notice(
                "info",
                "Offline.",
                "Searching My patients only.",
                None
            ))
        );
        assert_eq!(by_mrn.patients.len(), 1);
        assert_eq!(by_mrn.patients[0].name, "Example, Synthia");
        assert!(none.patients.is_empty());
        assert_eq!(none.empty.as_deref(), Some("No patients match."));
    }

    /// A search the server would refuse is refused here, in the server's words for each rule, and nothing is sent.
    #[tokio::test]
    async fn a_search_that_cant_run_never_leaves_the_computer() {
        let server = FakeServer::start(|_| (200, panel_answer(&[], "onprem", "1")));
        let client = signed_in(&[&server.url]);
        let store = memory_store();
        let control = "a\u{0}b";
        for (name, birthdate, mrn, problem) in [
            ("", " ", "", "Enter a name, date of birth or MRN."),
            ("a", "", "", "Name must be at least 2 letters."),
            (
                &"a".repeat(101),
                "",
                "",
                "Name must be 100 characters or fewer.",
            ),
            (control, "", "", "Name contains an unsupported character."),
            (
                "",
                "05/02/1980",
                "",
                "Date of birth must be a full date, such as 1980-05-02.",
            ),
            ("", "2999-01-01", "", "Date of birth must be in the past."),
            (
                "",
                "",
                &"9".repeat(21),
                "MRN must be 20 characters or fewer.",
            ),
            ("", "", control, "MRN contains an unsupported character."),
        ] {
            let found = search(&client, &store, name, birthdate, mrn, false)
                .await
                .unwrap();
            assert_eq!(found.problems, [problem], "{name:?} {birthdate:?} {mrn:?}");
        }
        let live = search(&client, &store, "", "", "", true).await.unwrap();
        assert_eq!(
            live.hint.as_deref(),
            Some("Enter a name, date of birth or MRN.")
        );
        assert!(live.problems.is_empty());
        assert!(server.requests().is_empty(), "nothing sent");
    }

    /// The background round asks for no patient: each read is recorded per patient on the server, and a round runs
    /// every 10 seconds.
    #[tokio::test]
    async fn a_round_never_asks_for_patients() {
        let server = FakeServer::start(|request| {
            if request.0.contains("/api/desktop/patients") {
                (200, panel_answer(&[], "onprem", "1"))
            } else if request.0.starts_with("GET /api/sync/") {
                (
                    200,
                    json!({ "watermark": "1", "quickTexts": [] }).to_string(),
                )
            } else {
                (200, json!({ "watermark": "1", "drafts": [] }).to_string())
            }
        });
        let client = signed_in(&[&server.url]);
        let store = memory_store();
        store::lock(&store)
            .replace_panel(
                owner(),
                &[serde_json::from_value(chart_json(PATIENT, "Penicillin")).unwrap()],
            )
            .unwrap();
        store::lock(&store)
            .replace_panel_list(
                owner(),
                &[],
                &PanelState {
                    fetched_at: 1,
                    watermark: "1".to_owned(),
                    site: "onprem".to_owned(),
                    position: None,
                    more: false,
                },
            )
            .unwrap();

        for _ in 0..3 {
            assert_eq!(client.round(&store).await.problem, None);
        }

        assert!(!server.requests().is_empty());
        assert!(
            server
                .requests()
                .iter()
                .all(|request| !request.0.contains("/api/desktop/patients")),
            "{:?}",
            server.requests()
        );
    }

    /// A sign-out, and another clinician's sign-in, while a chart is on its way: the answer was asked with the first
    /// clinician's token, so it is filed under no one.
    #[tokio::test]
    async fn a_chart_fetched_before_a_sign_out_is_not_stored_for_the_next_clinician() {
        let (heard, mut hearing) = tokio::sync::mpsc::unbounded_channel();
        let (go, going) = std::sync::mpsc::channel::<()>();
        let going = Arc::new(StdMutex::new(going));
        let colleague = "018f0000-0000-7000-8000-0000000000c2";
        // A server that answers the sign-in while the chart's answer waits: a connection each, on threads of their own.
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let (heard, going) = (heard.clone(), Arc::clone(&going));
                std::thread::spawn(move || {
                    let stream = stream.unwrap();
                    let request = read_request(&stream);
                    let body = if request.0.starts_with("POST /api/desktop/sign-in") {
                        json!({ "token": "the-colleagues-token", "displayName": "Dr. Colleague",
                            "expiresAt": "2099-01-01T00:00:00Z",
                            "offlineAccess": { "clinicianId": colleague, "expiresUnixSeconds": 4_102_444_800u64 } })
                        .to_string()
                    } else {
                        heard.send(()).unwrap();
                        going.lock().unwrap().recv().unwrap();
                        chart_answer(PATIENT, "Penicillin", "onprem", "100")
                    };
                    write!(
                        &stream,
                        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\n\
                         Connection: close\r\n\r\n{body}",
                        body.len()
                    )
                    .unwrap();
                });
            }
        });
        let credentials = credentials(Some(offline_session()));
        let client = client_with(&[&url], &credentials);
        let store = memory_store();

        let (refreshed, ()) = tokio::join!(refresh_chart(&client, &store, patient_id()), async {
            hearing.recv().await.unwrap();
            client.forget_kept().unwrap();
            client
                .sign_in("colleague@example.com", "synthetic", "123456")
                .await
                .unwrap();
            go.send(()).unwrap();
        });

        assert!(refreshed.is_err(), "refused: {refreshed:?}");
        assert_eq!(
            saved(&credentials).unwrap()["token"],
            "the-colleagues-token"
        );
        let db = store::lock(&store);
        for anyone in [owner(), colleague.parse().unwrap()] {
            assert!(db.stored_chart(anyone, patient_id()).unwrap().is_none());
        }
    }

    /// Charts opened in the Patients view stay out of the downloaded set: the Offline charts view's panel and the
    /// draft sync's scope are the download's alone, so the draft sync never sends the server more than it took.
    #[tokio::test]
    async fn the_draft_scope_stays_the_downloaded_set() {
        let store = memory_store();
        let downloaded = "018f0000-0000-7000-8000-000000000050";
        store::lock(&store)
            .replace_panel(
                owner(),
                &[serde_json::from_value(chart_json(downloaded, "Latex")).unwrap()],
            )
            .unwrap();
        for n in 1..=30 {
            let id = format!("018f0000-0000-7000-8000-{n:012}");
            let answer = chart_answer(&id, "Penicillin", "onprem", "100");
            let server = FakeServer::start(move |_| (200, answer.clone()));
            refresh_chart(&signed_in(&[&server.url]), &store, id.parse().unwrap())
                .await
                .unwrap();
        }

        let db = store::lock(&store);
        let (_, scope) = db.clinical_pull_scope(owner()).unwrap();
        assert_eq!(scope, [downloaded]);
        assert_eq!(db.offline_panel(owner()).unwrap().len(), 1);
        assert!(
            db.save_clinical_draft(owner(), patient_id(), "Synthetic")
                .is_err(),
            "no drafts on a chart opened here"
        );
        assert!(db.stored_chart(owner(), patient_id()).unwrap().is_some());
        drop(db);

        // A download that lists a chart opened here takes it into the set; one that no longer lists a downloaded
        // chart drops it, and leaves the opened ones.
        let opened: Chart = serde_json::from_value(chart_json(PATIENT, "Penicillin")).unwrap();
        let mut db = store::lock(&store);
        db.replace_panel(owner(), &[opened]).unwrap();
        assert_eq!(db.clinical_pull_scope(owner()).unwrap().1, [PATIENT]);
        assert!(
            db.stored_chart(owner(), downloaded.parse().unwrap())
                .unwrap()
                .is_none()
        );
        assert!(
            db.stored_chart(
                owner(),
                "018f0000-0000-7000-8000-000000000002".parse().unwrap()
            )
            .unwrap()
            .is_some()
        );
    }

    /// A refreshed panel that no longer lists a patient prunes the chart kept from opening it, but not a downloaded
    /// chart (the download decides those), nor one with a draft or a recording not yet sent.
    #[tokio::test]
    async fn a_panel_refresh_prunes_charts_no_longer_on_the_panel_but_keeps_downloaded_ones_and_ones_with_unsent_work()
     {
        let store = memory_store();
        let id = |n: u32| format!("018f0000-0000-7000-8000-{n:012}");
        let uuid = |n: u32| id(n).parse::<Uuid>().unwrap();
        // 1: on the new panel; 2: off it; 3: off it, downloaded; 4: off it, a draft unsent; 5: off it, a recording.
        store::lock(&store)
            .replace_panel(
                owner(),
                &[serde_json::from_value(chart_json(&id(3), "Latex")).unwrap()],
            )
            .unwrap();
        for n in [1, 2, 4, 5] {
            let answer = chart_answer(&id(n), "Penicillin", "onprem", "100");
            let server = FakeServer::start(move |_| (200, answer.clone()));
            refresh_chart(&signed_in(&[&server.url]), &store, uuid(n))
                .await
                .unwrap();
        }
        {
            // Work written while the charts were downloaded, then left unsent when they weren't any more.
            let mut db = store::lock(&store);
            let all: Vec<Chart> = [4, 5]
                .iter()
                .map(|n| serde_json::from_value(chart_json(&id(*n), "Penicillin")).unwrap())
                .collect();
            db.replace_panel(owner(), &all).unwrap();
            db.save_clinical_draft(owner(), uuid(4), "Synthetic draft")
                .unwrap();
            db.save_recording(owner(), uuid(5), "audio/webm", &[1, 2, 3])
                .unwrap();
            db.replace_panel(
                owner(),
                &[serde_json::from_value(chart_json(&id(3), "Latex")).unwrap()],
            )
            .unwrap();
            for n in [4, 5] {
                let chart: Chart =
                    serde_json::from_value(chart_json(&id(n), "Penicillin")).unwrap();
                db.keep_chart(owner(), &chart, 1, ("onprem", "100", None))
                    .unwrap();
            }
        }
        let first = id(1);
        let server = FakeServer::start(move |_| {
            (
                200,
                panel_answer(
                    &[listed(&first, "Synthetic", "Avery", "SYN0000001", true)],
                    "onprem",
                    "101",
                ),
            )
        });

        let refreshed = refresh_panel(&signed_in(&[&server.url]), &store)
            .await
            .unwrap();

        assert!(refreshed.changed);
        let db = store::lock(&store);
        let kept = |n| db.stored_chart(owner(), uuid(n)).unwrap().is_some();
        assert!(kept(1), "on the panel");
        assert!(!kept(2), "pruned");
        assert!(kept(3), "downloaded");
        assert!(kept(4), "a draft not yet sent");
        assert!(kept(5), "a recording not yet sent");
        let (list, state) = db.panel_list(owner()).unwrap();
        assert_eq!(list.len(), 1);
        assert_eq!(state.unwrap().watermark, "101");
        let view = panel(&signed_in(&[&nothing_there()]), &db).unwrap();
        assert_eq!(view.patients[0].name, "Synthetic, Avery");
        assert_eq!(view.patients[0].born, "May 2, 1980");
        assert_eq!(view.zone.as_deref(), Some("America/Chicago"));
    }

    /// Refreshes the panel from a server answering a list of one other patient, `more` or not, from `copy`.
    async fn refresh_listing_another(store: &StdMutex<Store>, more: bool, copy: Value) -> Refresh {
        let other = listed(
            "018f0000-0000-7000-8000-000000000077",
            "Example",
            "Blake",
            "SYN0000077",
            true,
        );
        let answer = panel_answer_at(&[other], more, copy);
        let server = FakeServer::start(move |_| (200, answer.clone()));
        refresh_panel(&signed_in(&[&server.url]), store)
            .await
            .unwrap()
    }

    fn chart_kept(store: &StdMutex<Store>) -> bool {
        store::lock(store)
            .stored_chart(owner(), patient_id())
            .unwrap()
            .is_some()
    }

    /// The panel list holds only the first 100 of a larger panel: one that says more patients are on the panel than it
    /// lists prunes no chart, since a chart opened for a patient past the hundredth is as much on the panel as before.
    /// The same list, whole, prunes it.
    #[tokio::test]
    async fn a_panel_with_more_patients_than_it_lists_prunes_nothing() {
        let store = memory_store();
        open_from(
            &store,
            chart_answer_at(PATIENT, "Penicillin", copy("onprem", "1", Some("0/100"))),
        )
        .await;

        let more = refresh_listing_another(&store, true, copy("onprem", "2", Some("0/200"))).await;
        assert!(more.changed, "the list is kept");
        assert!(chart_kept(&store), "not pruned");
        assert!(
            store::lock(&store)
                .panel_list(owner())
                .unwrap()
                .1
                .unwrap()
                .more
        );

        refresh_listing_another(&store, false, copy("onprem", "3", Some("0/300"))).await;
        assert!(!chart_kept(&store), "pruned by a whole list");
    }

    /// A list from the cloud's lagging copy, behind the position a chart was answered at, doesn't prune it: the patient
    /// may be on the panel since. One that names no position doesn't prune a chart kept with one either; one at or past
    /// its position does.
    #[tokio::test]
    async fn a_lagging_list_does_not_prune_a_chart_the_clinic_answered_later() {
        let store = memory_store();
        open_from(
            &store,
            chart_answer_at(PATIENT, "Penicillin", copy("onprem", "1", Some("0/300"))),
        )
        .await;

        let lagging =
            refresh_listing_another(&store, false, copy("cloud", "9", Some("0/200"))).await;
        assert!(lagging.changed, "nothing kept to compare the list with");
        assert!(chart_kept(&store), "behind the chart");
        let older_server = refresh_listing_another(&store, false, copy("cloud", "9", None)).await;
        assert!(!older_server.changed, "behind the kept list");
        assert!(chart_kept(&store), "no position");

        refresh_listing_another(&store, false, copy("cloud", "9", Some("0/300"))).await;
        assert!(!chart_kept(&store), "at its position");
    }

    /// The panel list follows the same rule as a chart: the cloud's lagging copy doesn't replace a newer list; with no
    /// server, the kept list is labeled offline; never fetched, it says it needs a server.
    #[tokio::test]
    async fn a_panel_answer_is_kept_by_the_same_rule() {
        let store = memory_store();
        let never = refresh_panel(&signed_in(&[&nothing_there()]), &store)
            .await
            .unwrap();
        let never = never.notice.unwrap();
        assert_eq!(
            (never.state.as_str(), never.text.as_str()),
            ("Offline.", "No saved list.")
        );

        let clinic = FakeServer::start(|_| {
            (
                200,
                panel_answer_at(
                    &[listed(PATIENT, "Synthetic", "Avery", "SYN0000001", true)],
                    false,
                    copy("onprem", "100", Some("0/200")),
                ),
            )
        });
        refresh_panel(&signed_in(&[&clinic.url]), &store)
            .await
            .unwrap();
        for lagging in [
            copy("cloud", "100", Some("0/1FF")),
            copy("cloud", "500", None),
        ] {
            let answer = panel_answer_at(&[], false, lagging.clone());
            let server = FakeServer::start(move |_| (200, answer.clone()));
            let kept = refresh_panel(&signed_in(&[&server.url]), &store)
                .await
                .unwrap();
            assert!(!kept.changed, "{lagging}");
            let kept = kept.notice.unwrap();
            assert_eq!(
                (kept.state.as_str(), kept.text.as_str()),
                ("Not refreshed.", "Showing the list as of {at}.")
            );
            assert_eq!(store::lock(&store).panel_list(owner()).unwrap().0.len(), 1);
        }
        let caught_up = FakeServer::start(|_| {
            (
                200,
                panel_answer_at(
                    &[listed(PATIENT, "Synthetic", "Avery", "SYN0000001", true)],
                    false,
                    copy("cloud", "100", Some("0/200")),
                ),
            )
        });
        assert!(
            refresh_panel(&signed_in(&[&caught_up.url]), &store)
                .await
                .unwrap()
                .changed
        );
        let state = store::lock(&store).panel_list(owner()).unwrap().1.unwrap();
        assert_eq!(
            (state.site.as_str(), state.position.as_deref()),
            ("cloud", Some("0/200"))
        );

        let offline = refresh_panel(&signed_in(&[&nothing_there()]), &store)
            .await
            .unwrap();
        let notice = offline.notice.unwrap();
        assert_eq!(
            (notice.state.as_str(), notice.text.as_str()),
            ("Offline.", "Showing the list as of {at}.")
        );
    }

    /// A chart stored before the patients API's vital signs, notes and allergy state were sent still reads, and says
    /// the vital signs aren't in it.
    #[test]
    fn a_copy_made_before_the_new_fields_still_reads() {
        let old: Chart = serde_json::from_str(
            r#"{"id":"018f0000-0000-7000-8000-000000000001","name":"Avery Synthetic","mrn":"SYN1","birthDate":"1980-05-02",
            "gender":"female","allergies":[],"medications":[],"conditions":[],"visits":[]}"#,
        )
        .unwrap();
        assert_eq!(old.latest_vitals, None);
        let shown = shown(&old, None);
        assert_eq!(
            shown.vitals_empty.as_deref(),
            Some("Not downloaded. Select Refresh to see vital signs.")
        );
        assert_eq!(
            shown.no_chips.unwrap().main,
            "No allergy information recorded"
        );
        assert_eq!(shown.notes_empty.as_deref(), Some("No signed notes."));
        // Stored again, an old copy stays as a build before the vital signs wrote it.
        assert!(
            !serde_json::to_string(&old)
                .unwrap()
                .contains("latestVitals")
        );
    }

    #[test]
    fn dates_are_written_as_the_staff_pages_write_them() {
        assert_eq!(plain_date("1980-05-02"), "May 2, 1980");
        assert_eq!(plain_date("2026-12-25"), "Dec 25, 2026");
        assert_eq!(plain_date("not a date"), "not a date");
    }

    /// Rows of every table the offline charts are kept in (charts.rs): none of a chart under emergency access.
    fn kept_rows(store: &StdMutex<Store>) -> i64 {
        store::lock(store)
            .unlock(|db| {
                db.query_row(
                    "SELECT (SELECT count(*) FROM offline_charts) + (SELECT count(*) FROM panel_patients)
                        + (SELECT count(*) FROM offline_chart_downloads) + (SELECT count(*) FROM panel_state)",
                    [],
                    |row| row.get(0),
                )
            })
            .unwrap()
    }

    const OTHER: &str = "018f0000-0000-7000-8000-000000000002";
    const UNTIL: &str = "2099-11-29T13:04:05.1234567+00:00";

    /// The chart answered under emergency access, until `until`.
    fn emergency_answer(id: &str, until: &str) -> String {
        json!({ "chart": chart_json(id, "Penicillin"), "copy": copy("onprem", "7", Some("0/16B3748")),
            "emergencyAccess": { "until": until } })
        .to_string()
    }

    /// The patients API as the emergency access screens use it: PATIENT has an access in force until UNTIL; OTHER is
    /// on the panel.
    fn emergency_api(request: &crate::test_support::Request) -> (u16, String) {
        let path = request.0.split_once(' ').unwrap().1;
        match path {
            p if p.ends_with("/emergency-access") => (
                200,
                json!({ "until": UNTIL, "clinicTimeZone": "America/Chicago" }).to_string(),
            ),
            p if p.ends_with("/assign") => (200, json!({ "onPanel": true }).to_string()),
            p if p.ends_with("/unassign") => (
                200,
                json!({ "onPanel": false, "emergencyAccess": { "until": UNTIL } }).to_string(),
            ),
            p if p.contains(OTHER) => (200, chart_answer(OTHER, "Penicillin", "onprem", "8")),
            _ => (200, emergency_answer(PATIENT, UNTIL)),
        }
    }

    /// Emergency access from the chart: the reason is posted as the Reason page posts it; the chart is asked for with
    /// emergencyAccess=true, shown, held in memory for that chart only and never written to the store; a redraw finds
    /// it while the access lasts and the session is the one that asked, and nothing once it has ended, the window
    /// locked, another chart opened or the clinician signed out. A patient on the panel after all holds nothing.
    #[tokio::test]
    async fn a_chart_under_emergency_access_is_shown_held_in_memory_and_never_kept() {
        let server = FakeServer::start(emergency_api);
        let client = signed_in(&[&server.url]);
        let store = memory_store();

        let started = start_emergency_access(&client, patient_id(), "Covering the ED tonight.")
            .await
            .unwrap();
        assert_eq!(started.until, UNTIL);
        let opened = emergency_chart(&client, patient_id(), 1).await.unwrap();
        assert_eq!(opened.until.as_deref(), Some(UNTIL));
        assert_eq!(opened.until_millis, utc_millis(UNTIL));
        assert!(!opened.on_panel && !opened.clock_disagrees);
        assert_eq!(
            opened.chart.unwrap().name,
            "Avery Synthetic",
            "named as sent when not named apart"
        );
        assert_eq!(opened.zone.as_deref(), Some("America/Chicago"));

        // Held for a redraw of this chart, by this session, and nowhere in the store.
        assert!(held_chart(&client, patient_id()).is_some());
        assert!(
            held_chart(&client, OTHER.parse().unwrap()).is_none(),
            "another chart drops it"
        );
        assert!(
            held_chart(&client, patient_id()).is_none(),
            "and it stays dropped"
        );
        assert_eq!(kept_rows(&store), 0);
        assert!(
            chart(&client, &store::lock(&store), patient_id())
                .unwrap()
                .chart
                .is_none()
        );

        // The lock, a sign-out, and the access's end each drop it.
        emergency_chart(&client, patient_id(), 2).await.unwrap();
        forget_held_unless(&client, true);
        assert!(
            held_chart(&client, patient_id()).is_some(),
            "still open, and in force"
        );
        forget_held_unless(&client, false);
        assert!(!holds_a_chart(&client), "locked");
        emergency_chart(&client, patient_id(), 3).await.unwrap();
        client.forget_kept().unwrap();
        assert!(held_chart(&client, patient_id()).is_none(), "signed out");
        assert!(!holds_a_chart(&client));
        let client = signed_in(&[&server.url]);
        emergency_chart(&client, patient_id(), 4).await.unwrap();
        client.emergency().held.as_mut().unwrap().until_millis = charts::now_millis() - 1;
        forget_held_unless(&client, true);
        assert!(!holds_a_chart(&client), "ended");

        // On the panel after all: a panel chart, nothing held.
        let panel = emergency_chart(&client, OTHER.parse().unwrap(), 5)
            .await
            .unwrap();
        assert!(panel.on_panel && panel.chart.is_none());
        assert!(!holds_a_chart(&client));
        assert_eq!(kept_rows(&store), 0, "nothing of it was ever kept");

        let requests: Vec<(String, String)> = server
            .requests()
            .into_iter()
            .map(|(path, _, body)| (path, body))
            .collect();
        let base = format!("/api/desktop/patients/{PATIENT}");
        assert_eq!(requests[0].0, format!("POST {base}/emergency-access"));
        assert_eq!(
            serde_json::from_str::<Value>(&requests[0].1).unwrap(),
            json!({ "reason": "Covering the ED tonight." })
        );
        assert_eq!(
            requests[1].0,
            format!("GET {base}/chart?emergencyAccess=true")
        );
    }

    /// The holding rules: an answer for an open since closed or replaced is not held; one whose end has already passed
    /// by this computer's clock is neither held nor returned as a chart; an administrator's session sends nothing.
    #[tokio::test]
    async fn only_the_open_asked_for_is_held_and_never_past_its_end_by_this_clock() {
        for meanwhile in ["closed", "replaced"] {
            let (heard, mut hearing) = tokio::sync::mpsc::unbounded_channel();
            let (go, going) = std::sync::mpsc::channel::<()>();
            let going = StdMutex::new(Some(going));
            let server = FakeServer::start(move |request| {
                if request.0.contains(PATIENT) {
                    heard.send(()).unwrap();
                    if let Some(going) = going.lock().unwrap().take() {
                        going.recv().unwrap();
                    }
                }
                emergency_api(request)
            });
            let client = signed_in(&[&server.url]);
            let (late, ()) = tokio::join!(emergency_chart(&client, patient_id(), 10), async {
                hearing.recv().await.unwrap();
                match meanwhile {
                    "closed" => forget_held(&client),
                    // Another chart opened meanwhile: its ask makes its own open the one wanted, so the first's answer
                    // is for nobody.
                    _ => client.emergency().wanted = Some((OTHER.parse().unwrap(), 11)),
                }
                go.send(()).unwrap();
            });
            assert!(
                matches!(late, Err(Failed::Stopped { .. })),
                "{meanwhile}: {late:?}"
            );
            assert!(!holds_a_chart(&client), "{meanwhile}: nothing held");
            assert!(held_chart(&client, patient_id()).is_none());
        }

        // This computer's clock ahead of the server's: an access the server says is in force is over here.
        let past = "2001-01-01T00:00:00+00:00".to_owned();
        let server = FakeServer::start(move |_| (200, emergency_answer(PATIENT, &past)));
        let client = signed_in(&[&server.url]);
        let ended = emergency_chart(&client, patient_id(), 12).await.unwrap();
        assert!(ended.clock_disagrees && ended.chart.is_none() && !ended.on_panel);
        assert!(!holds_a_chart(&client));
        assert_eq!(
            server.requests().len(),
            1,
            "asked once, never again by itself"
        );

        // An administrator's session: refused here, nothing sent.
        let mut session = offline_session();
        session["roles"] = json!(["Admin"]);
        let admin = client_with(&[&server.url], &credentials(Some(session)));
        assert_eq!(
            emergency_chart(&admin, patient_id(), 13).await.unwrap_err(),
            Failed::Refused {
                words: asking::NOT_CLINICIAN.to_owned(),
                fields: Default::default()
            }
        );
        assert!(
            start_emergency_access(&admin, patient_id(), "Covering the ED tonight.")
                .await
                .is_err()
        );
        assert!(
            change_panel(&admin, &memory_store(), patient_id(), true)
                .await
                .is_err()
        );
        assert_eq!(
            server.requests().len(),
            1,
            "nothing sent for the administrator"
        );
    }

    /// "Add to my patients" and "Remove from my patients": posted to their routes; confirmed, what was held goes, and
    /// after a removal the kept copy goes (its unsent drafts staying); a change that failed or wasn't confirmed leaves
    /// both, and is sent once. An unconfirmed start of emergency access is said as unknown, sent once.
    #[tokio::test]
    async fn the_panels_changes_drop_what_is_held_only_when_confirmed() {
        let server = FakeServer::start(emergency_api);
        let client = signed_in(&[&server.url]);
        let store = memory_store();
        refresh_chart(&client, &store, OTHER.parse().unwrap())
            .await
            .unwrap();
        let kept = || {
            store::lock(&store)
                .stored_chart(owner(), OTHER.parse().unwrap())
                .unwrap()
                .is_some()
        };
        assert!(kept());

        emergency_chart(&client, patient_id(), 20).await.unwrap();
        let added = change_panel(&client, &store, patient_id(), true)
            .await
            .unwrap();
        assert!(added.on_panel);
        assert!(!holds_a_chart(&client), "confirmed: dropped");

        emergency_chart(&client, patient_id(), 21).await.unwrap();
        let removed = change_panel(&client, &store, OTHER.parse().unwrap(), false)
            .await
            .unwrap();
        assert_eq!(removed.emergency_access.unwrap().until, UNTIL);
        assert!(!kept(), "the kept copy of a chart taken off the panel goes");

        // Not confirmed, or refused: nothing changes here, and nothing is sent again.
        for (status, body) in [
            (503, "{}"),
            (crate::test_support::HANG_UP, "{}"),
            (403, r#"{"problem":"Not one of your patients."}"#),
        ] {
            let failing = FakeServer::start(move |request| {
                if request.0.starts_with("POST") {
                    (status, body.to_owned())
                } else {
                    emergency_api(request)
                }
            });
            let client = signed_in(&[&failing.url]);
            emergency_chart(&client, patient_id(), 22).await.unwrap();
            let failed = change_panel(&client, &store, patient_id(), false)
                .await
                .unwrap_err();
            if status == 403 {
                assert!(matches!(failed, Failed::Refused { .. }), "{failed:?}");
            } else {
                assert!(
                    matches!(failed, Failed::Unknown { .. }),
                    "{status}: {failed:?}"
                );
            }
            assert!(holds_a_chart(&client), "{status}: still held");
            let started =
                start_emergency_access(&client, patient_id(), "Covering the ED tonight.").await;
            if status != 403 {
                assert!(
                    matches!(started, Err(Failed::Unknown { .. })),
                    "{status}: {started:?}"
                );
            }
            assert_eq!(
                failing
                    .requests()
                    .iter()
                    .filter(|(path, _, _)| path.starts_with("POST"))
                    .count(),
                2,
                "{status}: each once"
            );
            forget_held(&client);
        }
    }

    /// Asked again for the chart held (Refresh), the copy held stays while the answer is on its way, for a redraw meanwhile,
    /// and is replaced by it; refused, it goes; with no server, it stays while its access lasts. Another chart's ask drops
    /// it at once.
    #[tokio::test]
    async fn asking_again_keeps_the_copy_held_until_the_answer_replaces_it() {
        let (heard, mut hearing) = tokio::sync::mpsc::unbounded_channel();
        let (go, going) = std::sync::mpsc::channel::<u16>();
        let going = StdMutex::new(going);
        let asks = std::sync::atomic::AtomicUsize::new(0);
        let server = FakeServer::start(move |request| {
            if asks.fetch_add(1, std::sync::atomic::Ordering::SeqCst) == 0 {
                return emergency_api(request);
            }
            heard.send(()).unwrap();
            match going.lock().unwrap().recv().unwrap() {
                403 => (
                    403,
                    json!({ "problem": "Not one of your patients.", "code": "not-on-panel" })
                        .to_string(),
                ),
                _ => emergency_api(request),
            }
        });
        let client = signed_in(&[&server.url]);
        emergency_chart(&client, patient_id(), 40).await.unwrap();

        for answer in [200, 403] {
            let (asked, ()) = tokio::join!(emergency_chart(&client, patient_id(), 41), async {
                hearing.recv().await.unwrap();
                assert!(
                    held_chart(&client, patient_id()).is_some(),
                    "{answer}: kept while the ask is on its way"
                );
                go.send(answer).unwrap();
            });
            if answer == 200 {
                assert!(asked.unwrap().chart.is_some());
                assert!(held_chart(&client, patient_id()).is_some(), "replaced");
            } else {
                assert!(matches!(asked, Err(Failed::Refused { .. })));
                assert!(!holds_a_chart(&client), "refused: dropped");
            }
        }

        // No server: the copy held stays while its access lasts.
        let fresh = FakeServer::start(emergency_api);
        let client = signed_in(&[&fresh.url]);
        emergency_chart(&client, patient_id(), 42)
            .await
            .unwrap_or_else(|_| panic!("held"));
        let away = client_with(
            &[&crate::test_support::nothing_there()],
            &credentials(Some(offline_session())),
        );
        let unreachable = emergency_chart(&away, patient_id(), 43).await;
        assert!(
            matches!(unreachable, Err(Failed::Unreachable { .. })),
            "{unreachable:?}"
        );
        assert!(holds_a_chart(&client), "kept with no server");
        forget_held(&client);
    }

    /// A removal the server confirmed stands even when the kept copy can't be removed here: success, with the problem
    /// said apart from it.
    #[tokio::test]
    async fn a_confirmed_removal_is_a_success_even_if_the_kept_copy_stays() {
        let server = FakeServer::start(emergency_api);
        let client = signed_in(&[&server.url]);
        let store = memory_store();
        store::lock(&store)
            .unlock(|db| db.execute_batch("DROP TABLE offline_charts"))
            .unwrap();
        let removed = change_panel(&client, &store, patient_id(), false)
            .await
            .unwrap();
        assert!(!removed.on_panel);
        assert_eq!(
            removed.kept_copy_problem.as_deref(),
            Some("Not removed from this computer. Select Refresh.")
        );
    }

    /// Named apart by the server, the chart under emergency access is named as the panel names its charts: "Family, Given".
    #[tokio::test]
    async fn the_chart_under_emergency_access_is_named_as_the_panel_names_it() {
        let server = FakeServer::start(|_| {
            let mut chart = chart_json(PATIENT, "Penicillin");
            chart["familyName"] = json!("Synthetic");
            chart["givenName"] = json!("Avery");
            (200, json!({ "chart": chart, "copy": copy("onprem", "7", None), "emergencyAccess": { "until": UNTIL } }).to_string())
        });
        let client = signed_in(&[&server.url]);
        let opened = emergency_chart(&client, patient_id(), 1).await.unwrap();
        assert_eq!(opened.chart.unwrap().name, "Synthetic, Avery");
        assert_eq!(
            held_chart(&client, patient_id())
                .unwrap()
                .chart
                .unwrap()
                .name,
            "Synthetic, Avery"
        );
    }

    /// The chart held is the app's own, beside its session: another app in the same process (as the tests make)
    /// neither sees it nor drops it, by a lock, a sign-out or an ask of its own.
    #[tokio::test]
    async fn two_apps_never_share_the_chart_held() {
        let server = FakeServer::start(emergency_api);
        let one = signed_in(&[&server.url]);
        let two = signed_in(&[&server.url]);
        emergency_chart(&one, patient_id(), 1).await.unwrap();

        assert!(holds_a_chart(&one) && !holds_a_chart(&two));
        assert!(held_chart(&two, patient_id()).is_none());
        forget_held_unless(&two, false);
        forget_held(&two);
        emergency_chart(&two, OTHER.parse().unwrap(), 1)
            .await
            .unwrap();
        assert!(
            held_chart(&one, patient_id()).is_some(),
            "still held by the first app"
        );
    }

    /// Emergency access refused, and the access's end that the server writes, read as it writes it.
    #[tokio::test]
    async fn emergency_access_refusals_reach_the_page_and_times_are_read() {
        let server = FakeServer::start(|request| {
            if request.0.contains("emergency-access") {
                (
                    400,
                    json!({ "errors": { "reason": ["Reason must be 10 to 500 characters."] } })
                        .to_string(),
                )
            } else {
                (
                    403,
                    json!({ "problem": "Not one of your patients. Break the glass to open their chart.", "code": "not-on-panel" })
                        .to_string(),
                )
            }
        });
        let client = signed_in(&[&server.url]);
        let Failed::Refused { fields, .. } = start_emergency_access(&client, patient_id(), "ER")
            .await
            .unwrap_err()
        else {
            panic!("refused");
        };
        assert_eq!(fields["reason"], ["Reason must be 10 to 500 characters."]);
        let Failed::Refused { words, .. } = emergency_chart(&client, patient_id(), 30)
            .await
            .unwrap_err()
        else {
            panic!("refused");
        };
        assert!(words.starts_with("Not one of your patients."));
        assert!(!holds_a_chart(&client));

        assert_eq!(utc_millis("1970-01-01T00:00:00Z"), Some(0));
        assert_eq!(utc_millis("1970-01-01T01:00:00.5+01:00"), Some(500));
        assert_eq!(
            utc_millis("2026-11-29T13:04:05.1234567+00:00"),
            Some(1_795_957_445_123)
        );
        assert_eq!(
            utc_millis("2026-11-29T07:04:05-06:00"),
            Some(1_795_957_445_000)
        );
        assert_eq!(utc_millis("not a time"), None);
    }
}
