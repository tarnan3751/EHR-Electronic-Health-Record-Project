// One patient's offline chart: opening it, drawing it read-only, and clearing it. It is an inner screen of the view, in
// the list's place (index.html): the banner directly under the app bar, its name the h1, then "Back to offline charts",
// which shows the list again, as it was, the focus on the patient's button.

import { byId, el, muted, patientBanner, tag } from '../dom.js';
import { locked } from '../state.js';
import { call } from '../tauri.js';
import { clinicDay, clinicTime, plainDate } from '../time.js';
import { enableDraftSave, renderDraft, resetDraftEditor } from './drafts.js';
import { cancelRecording } from './recording.js';
import { offlineAvailable, selectedPatient, setReopenChart, setSelectedPatient } from './state.js';

let chartRequest = 0;
// The answer the open chart was drawn from: a redraw with the same answer leaves the chart as it is, notes open and the
// focus where it was.
let drawnKey = '';

// The patient as the list and the chart name them: "Family, Given" when the kept chart has the names apart, otherwise its
// `name` as it came (a chart kept by an older build, or from an older server).
export const listedName = (patient) => (patient.familyName && patient.givenName ? `${patient.familyName}, ${patient.givenName}` : patient.name);

export function clearChart() {
  chartRequest++;
  drawnKey = '';
  setSelectedPatient(null);
  byId('offline-chart').hidden = true;
  byId('charts-list').hidden = false;
  byId('chart-banner').replaceChildren();
  byId('chart-sections').replaceChildren();
  byId('saved-drafts').replaceChildren();
  byId('no-drafts').hidden = true;
  byId('saved-recordings').replaceChildren();
  cancelRecording();
  resetDraftEditor();
  enableDraftSave();
}

// A part of the chart under its caption (an h2: the patient's name is the h1). Each row is its words, or [words, ...more]
// for a tag after them; with none, the muted line that says so.
function chartSection(title, rows, none = 'None recorded.') {
  return el('section', {}, el('h2', { textContent: title }),
    rows.length ? el('ul', { className: 'sc-list' }, ...rows.map((row) => el('li', {}, ...[row].flat())))
      : muted(none));
}

// An allergy as the web chart lists it: its name and reaction, and a "High risk" danger tag when its criticality is
// high (nothing for any other).
const isHigh = (allergy) => String(allergy.criticality ?? '').toLowerCase() === 'high';

// Signed notes, read-only, each followed by its addenda in the order they were signed. Sensitive notes and addenda
// are never kept on this device; the line above the visits says how many items were left out. A note signed in four
// sections (the expansion plan's step 14) is shown in them; one signed before, in History, Assessment and Plan. A
// note's parts are under captions, not headings.
function signedNotes(notes, zone) {
  const stamp = (text) => clinicTime(text, zone);
  const part = (title, text) => [el('p', { className: 'desktop-note__label', textContent: title }), el('p', { className: 'sc-note__text', textContent: text })];
  return el('section', {}, el('h2', { textContent: 'Signed notes' }),
    ...(notes.length ? notes.map((note) => el('details', { className: 'sc-result desktop-note' },
      el('summary', { textContent: `Signed note · ${stamp(note.signedAt)} · ${note.signer}${note.addenda.length ? ` · ${note.addenda.length} ${note.addenda.length === 1 ? 'addendum' : 'addenda'}` : ''}` }),
      ...(note.subjective != null
        ? [...part('Subjective', note.subjective), ...part('Objective', note.objective ?? '')]
        : part('History', note.history)),
      ...part('Assessment', note.assessment), ...part('Plan', note.plan),
      ...note.addenda.flatMap((addendum) => part(`${addendum.notNoteAuthor ? `Addendum by ${addendum.author}, not the note's author` : `Addendum · ${addendum.author}`} · ${stamp(addendum.signedAt)}`, addendum.text)),
      ...(note.sensitiveAddendaNotKept
        ? [muted(`${note.sensitiveAddendaNotKept} sensitive ${note.sensitiveAddendaNotKept === 1 ? 'addendum is' : 'addenda are'} not shown offline.`)]
        : []),
    )) : [muted('No signed notes.')]));
}

export async function openChart(patient, reset = true) {
  if (locked) return;
  if (reset) clearChart();
  const request = ++chartRequest;
  const result = await call('offline_chart', { patient });
  if (!offlineAvailable || request !== chartRequest || !result) return;
  setSelectedPatient(patient);
  const { chart, drafts, recordings } = result;
  // What the list last answered (Download my charts) is over once a chart opens.
  byId('download-answer').replaceChildren();
  byId('charts-list').hidden = true;
  byId('offline-chart').hidden = false;
  const key = JSON.stringify(result);
  if (key === drawnKey) return;
  drawnKey = key;
  // The patient banner, as the web's (_PatientBanner.cshtml): the name, MRN, date of birth and gender, and the
  // allergies, high-criticality ones as a danger chip.
  const banner = patientBanner(
    { name: listedName(chart), mrn: chart.mrn, born: plainDate(chart.birthDate), gender: chart.gender },
    { level: 1, allergies: { items: chart.allergies.map((a) => ({ display: a.display, reaction: a.reaction, high: isHigh(a) })), status: chart.allergyStatus } },
  );
  // The patient's name, the chart's heading, takes the focus when the chart is opened, and keeps it across a redraw,
  // so a screen reader says whose chart it is.
  const heading = banner.querySelector('.sc-banner__name');
  heading.tabIndex = -1;
  const hadFocus = byId('chart-banner').contains(document.activeElement);
  byId('chart-banner').replaceChildren(banner);
  const details = (main, ...parts) => [main, ...parts.filter(Boolean)].join(' · ');
  byId('chart-sections').replaceChildren(
    // "No known allergies" was asked and recorded; it isn't the same as nothing recorded.
    chartSection('Allergies', chart.allergies.map((a) => [details(a.display, a.reaction), ...(isHigh(a) ? [' ', tag('High risk', 'danger')] : [])]),
      chart.allergyStatus === 'none-known' ? 'No known allergies.' : 'No allergy information recorded.'),
    chartSection('Medications', chart.medications.map((m) => details(m.display, m.dosage))),
    chartSection('Diagnoses', chart.conditions.map((c) => (c.onsetDate ? `${c.display} since ${plainDate(c.onsetDate)}` : c.display))),
    // Sensitive diagnoses and medications are never kept on this device: say so, rather than look complete.
    ...(chart.sensitiveNotKept
      ? [muted(`${chart.sensitiveNotKept} sensitive ${chart.sensitiveNotKept === 1 ? 'item is' : 'items are'} not shown offline.`)]
      : []),
    chartSection('Recent visits', chart.visits.map((v) => details(clinicDay(v.periodStart, chart.clinicTimeZone), v.reason,
      v.systolicMmHg != null && v.diastolicMmHg != null ? `${v.systolicMmHg}/${v.diastolicMmHg} mmHg` : '',
      v.heartRatePerMinute != null ? `${v.heartRatePerMinute}/min` : ''))),
    signedNotes(chart.notes ?? [], chart.clinicTimeZone),
  );
  byId('saved-drafts').replaceChildren(...drafts.map((draft) => renderDraft(patient, draft)));
  byId('saved-drafts').hidden = !drafts.length;
  byId('no-drafts').hidden = drafts.length > 0;
  byId('saved-recordings').replaceChildren(...recordings.map(({ problem }) =>
    el('li', { textContent: problem ?? 'Recording · Pending transcription' }),
  ));
  if (reset || hadFocus) {
    heading.focus();
    // Opened from the list, scrolled down it: the chart from its top, the banner under the app bar.
    if (reset) window.scrollTo(0, 0);
  }
}

// "Back to offline charts": the list again, as it was, the focus on the button that opened the chart.
byId('chart-back').addEventListener('click', (event) => {
  event.preventDefault();
  const patient = selectedPatient;
  clearChart();
  const opener = [...byId('offline-panel').querySelectorAll('button')].find((each) => each.dataset.patient === patient);
  (opener ?? byId('charts-list').querySelector('h1')).focus();
});

// The open chart again, as each redraw shows it, keeping what's typed in the draft box.
export function refreshChart() {
  if (selectedPatient) void openChart(selectedPatient, false);
}

setReopenChart((patient) => openChart(patient, false));
