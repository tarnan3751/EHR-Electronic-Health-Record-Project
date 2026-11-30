// One patient's offline chart: opening it, drawing it read-only, and clearing it.

import { byId, el } from '../dom.js';
import { locked } from '../state.js';
import { call } from '../tauri.js';
import { clinicStamp } from './clock.js';
import { enableDraftSave, renderDraft, resetDraftEditor } from './drafts.js';
import { cancelRecording } from './recording.js';
import { offlineAvailable, selectedPatient, setReopenChart, setSelectedPatient } from './state.js';

let chartRequest = 0;

export function clearChart() {
  chartRequest++;
  setSelectedPatient(null);
  byId('offline-chart').hidden = true;
  byId('chart-name').textContent = '';
  byId('chart-demographics').textContent = '';
  byId('chart-sections').replaceChildren();
  byId('saved-drafts').replaceChildren();
  byId('saved-recordings').replaceChildren();
  cancelRecording();
  resetDraftEditor();
  enableDraftSave();
}

function chartSection(title, rows, none = 'None recorded.') {
  return el('section', {}, el('h4', { textContent: title }),
    rows.length ? el('ul', { className: 'sc-list' }, ...rows.map((text) => el('li', { textContent: text })))
      : el('p', { className: 'sc-muted', textContent: none }));
}

// Signed notes, read-only, each followed by its addenda in the order they were signed. Sensitive notes and addenda
// are never kept on this device; the line above the visits says how many items were left out. A note signed in four
// sections (the expansion plan's step 14) is shown in them; one signed before, in History, Assessment and Plan.
function signedNotes(notes, zone) {
  const stamp = (text) => clinicStamp(text, zone);
  const part = (title, text) => [el('h5', { textContent: title }), el('p', { className: 'sc-note__text', textContent: text })];
  return el('section', {}, el('h4', { textContent: 'Signed notes' }),
    ...(notes.length ? notes.map((note) => el('details', { className: 'sc-result' },
      el('summary', { textContent: `Signed note · ${stamp(note.signedAt)} · ${note.signer}${note.addenda.length ? ` · ${note.addenda.length} ${note.addenda.length === 1 ? 'addendum' : 'addenda'}` : ''}` }),
      ...(note.subjective != null
        ? [...part('Subjective', note.subjective), ...part('Objective', note.objective ?? '')]
        : part('History', note.history)),
      ...part('Assessment', note.assessment), ...part('Plan', note.plan),
      ...note.addenda.flatMap((addendum) => part(`${addendum.notNoteAuthor ? `Addendum by ${addendum.author}, not the note's author` : `Addendum · ${addendum.author}`} · ${stamp(addendum.signedAt)}`, addendum.text)),
      ...(note.sensitiveAddendaNotKept
        ? [el('p', { className: 'sc-muted', textContent: `${note.sensitiveAddendaNotKept} sensitive ${note.sensitiveAddendaNotKept === 1 ? 'addendum is' : 'addenda are'} not shown offline.` })]
        : []),
    )) : [el('p', { className: 'sc-muted', textContent: 'No signed notes.' })]));
}

export async function openChart(patient, reset = true) {
  if (locked) return;
  if (reset) clearChart();
  const request = ++chartRequest;
  const result = await call('offline_chart', { patient });
  if (!offlineAvailable || request !== chartRequest || !result) return;
  setSelectedPatient(patient);
  const { chart, drafts, recordings } = result;
  byId('offline-chart').hidden = false;
  byId('chart-name').textContent = chart.name;
  byId('chart-demographics').textContent = `MRN ${chart.mrn} · Born ${chart.birthDate} · ${chart.gender}`;
  const details = (main, ...parts) => [main, ...parts.filter(Boolean)].join(' · ');
  byId('chart-sections').replaceChildren(
    // "No known allergies" was asked and recorded; it isn't the same as nothing recorded.
    chartSection('Allergies', chart.allergies.map((a) => details(a.display, a.reaction, a.criticality)),
      chart.allergyStatus === 'none-known' ? 'No known allergies.' : 'No allergy information recorded.'),
    chartSection('Medications', chart.medications.map((m) => details(m.display, m.dosage))),
    chartSection('Diagnoses', chart.conditions.map((c) => details(c.display, c.onsetDate))),
    // Sensitive diagnoses and medications are never kept on this device: say so, rather than look complete.
    ...(chart.sensitiveNotKept
      ? [el('p', { className: 'sc-muted', textContent: `${chart.sensitiveNotKept} sensitive ${chart.sensitiveNotKept === 1 ? 'item is' : 'items are'} not shown offline.` })]
      : []),
    chartSection('Recent visits', chart.visits.map((v) => details(clinicStamp(v.periodStart, chart.clinicTimeZone, false), v.reason,
      v.systolicMmHg != null && v.diastolicMmHg != null ? `${v.systolicMmHg}/${v.diastolicMmHg} mmHg` : '',
      v.heartRatePerMinute != null ? `${v.heartRatePerMinute} bpm` : ''))),
    signedNotes(chart.notes ?? [], chart.clinicTimeZone),
  );
  byId('saved-drafts').replaceChildren(...drafts.map((draft) => renderDraft(patient, draft)));
  if (!drafts.length) byId('saved-drafts').append(el('li', { className: 'sc-muted', textContent: 'No saved drafts.' }));
  byId('saved-recordings').replaceChildren(...recordings.map(({ problem }) =>
    el('li', { textContent: problem ?? 'Recording · Pending transcription' }),
  ));
}

// The open chart again, as each redraw shows it, keeping what's typed in the draft box.
export function refreshChart() {
  if (selectedPatient) void openChart(selectedPatient, false);
}

setReopenChart((patient) => openChart(patient, false));
