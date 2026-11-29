// The Patients view's chart screen, read-only, as the web chart shows it (Chart.cshtml, _PatientBanner.cshtml): the
// banner, then Allergies, Medications, Diagnoses and Vital signs, Clinical notes, and Recent visits. Drawn at once from
// what is kept, then asked of the server when the chart opens or Refresh is pressed, never from a redraw. The words are
// the Rust side's (patients.rs); times are written here, on the clinic's clock.

import { button, byId, el } from '../dom.js';
import { locked } from '../state.js';
import { call } from '../tauri.js';
import { actionButtons, closeChartAction, setChartHost } from './actions.js';
import { clinicTime, showNotice, signingOut, withAttributes } from './parts.js';

// The patient open, as the list listed them, or null.
let open = null;
// What the chart says of itself: the last refresh's notice, or before one, how old the kept copy is.
let notice = null;
let openInBrowser = false;
let zone = null;
let shownChart = '';
let request = 0;
// Moves on with each chart opened, so an open overtaken by another doesn't ask the server too.
let opens = 0;

const browserButton = (patient) =>
  button('Open in browser', () => call('open_patient_in_browser', { patient }), 'sc-btn sc-btn--compact');

// Opens `patient`'s chart: the kept copy at once, then the server's.
export async function openChart(patient) {
  open = patient;
  notice = null;
  openInBrowser = false;
  shownChart = '';
  closeChartAction();
  drawBanner(null);
  byId('patient-actions').replaceChildren();
  byId('patient-chart').replaceChildren();
  byId('patient-sensitive').hidden = true;
  showNotice(byId('patient-notice'), null);
  byId('patient-name').focus();
  const mine = ++opens;
  await drawChart(true);
  if (mine !== opens) return;
  await refreshChart();
}

export function closeChart() {
  open = null;
  request++;
  closeChartAction();
}

// The chart from the store. `fresh` takes the kept copy's own notice, when it opens.
export async function drawChart(fresh = false) {
  const patient = open;
  if (!patient || locked || signingOut) return;
  const view = await call('patient_chart', { patient: patient.id });
  if (!view || open !== patient) return;
  zone = view.zone;
  if (fresh) notice = view.notice;
  drawNotice(patient);
  const shown = JSON.stringify(view.chart);
  if (shown === shownChart) return;
  shownChart = shown;
  drawBanner(view.chart);
  drawSensitive(view.chart);
  // The other screens about this patient (actions.js), offered once there is a chart to open them over.
  byId('patient-actions').replaceChildren(...(view.chart ? actionButtons() : []));
  // The notes open, and the one with the focus, stay so.
  const chartPlace = byId('patient-chart');
  const opened = new Set([...chartPlace.querySelectorAll('details[open]')].map((note) => note.dataset.note));
  const focused = document.activeElement?.closest('#patient-chart details')?.dataset.note;
  chartPlace.replaceChildren(...(view.chart ? sections(view.chart) : []));
  for (const note of chartPlace.querySelectorAll('details')) {
    if (opened.has(note.dataset.note)) note.open = true;
    if (focused !== undefined && note.dataset.note === focused) note.querySelector('summary').focus();
  }
}

// Drawn again only when it changed, so a redraw doesn't take the focus from "Open in browser".
function drawNotice(patient) {
  const place = byId('patient-notice');
  if (showNotice(place, notice, zone, openInBrowser) && openInBrowser) place.append(' ', browserButton(patient.id));
}

// Asks the server for the chart open: when it opens, or Refresh is pressed.
export async function refreshChart() {
  const patient = open;
  if (!patient || locked || signingOut) return;
  const mine = ++request;
  const refresh = byId('patient-refresh');
  const hadFocus = document.activeElement === refresh;
  refresh.disabled = true;
  try {
    const answer = await call('refresh_patient_chart', { patient: patient.id });
    if (mine !== request || open !== patient) return;
    if (answer) {
      notice = answer.notice;
      openInBrowser = answer.openInBrowser;
      zone = answer.zone ?? zone;
    } else {
      // The command failed, and call() says why in words the store's answer would clear, so the store isn't read:
      // the notice just no longer says a check is under way.
      const kept = shownChart !== '' && shownChart !== 'null';
      notice = kept
        ? { tone: 'warning', state: 'Not refreshed.', text: notice?.at != null ? 'Showing the saved copy from {at}.' : 'Showing the saved copy.', at: notice?.at ?? null }
        : { tone: 'danger', state: 'Not opened.', text: 'Select Refresh to try again.', at: null };
      openInBrowser = false;
      if (!locked) drawNotice(patient);
      return;
    }
  } finally {
    refresh.disabled = false;
    // Disabled, it lost the focus; it gets it back unless the person has moved it since.
    if (hadFocus && (!document.activeElement || document.activeElement === document.body)) refresh.focus();
  }
  await drawChart();
}

byId('patient-refresh').addEventListener('click', refreshChart);
setChartHost({ patient: () => open, refresh: refreshChart });

// The banner: from the chart kept, or, before one is, from the list's row.
function drawBanner(chart) {
  const who = chart ?? open;
  byId('patient-banner').hidden = !who;
  if (!who) {
    // Emptied too, so nothing of the last patient stays in the page.
    for (const id of ['patient-name', 'patient-mrn', 'patient-born', 'patient-gender']) byId(id).textContent = '';
    byId('patient-allergies').replaceChildren();
    return;
  }
  byId('patient-name').textContent = who.name;
  byId('patient-mrn').textContent = who.mrn;
  byId('patient-born').textContent = `Born ${who.born}`;
  byId('patient-gender').textContent = chart?.gender ?? '';
  const chip = (c) => el('li', { className: `sc-allergy${c.kind ? ` sc-allergy--${c.kind}` : ''}` },
    ...(c.prefix ? [`${c.prefix} `] : []), el('strong', { textContent: c.main }), ...(c.detail ? [`: ${c.detail}`] : []));
  byId('patient-allergies').replaceChildren(...(!chart ? [] : chart.chips.length
    ? [withAttributes(el('ul', {}, ...chart.chips.map(chip)), { 'aria-label': 'Allergies' })]
    : [el('span', { className: `sc-allergy${chart.noChips.kind ? ` sc-allergy--${chart.noChips.kind}` : ''}`, textContent: chart.noChips.main })]));
}

// Sensitive items the server left out: never kept here, and shown only in the web app, where showing them is logged.
function drawSensitive(chart) {
  const place = byId('patient-sensitive');
  place.hidden = !chart?.sensitive;
  if (!chart?.sensitive) return;
  place.replaceChildren(el('span', { className: 'sc-notice__state', textContent: 'Sensitive items hidden.' }),
    ` ${chart.sensitive} `, browserButton(chart.id));
}

function panel(key, title, ...content) {
  const id = `patient-chart-${key}`;
  // A panel's own actions (actions.js) follow what it lists.
  const offered = actionButtons(key);
  const section = el('section', { className: 'sc-panel' }, el('h2', { className: 'sc-panel__title', id, textContent: title }), ...content,
    ...(offered.length ? [el('div', { className: 'sc-actions' }, ...offered)] : []));
  section.setAttribute('aria-labelledby', id);
  return section;
}

const muted = (text) => el('p', { className: 'sc-muted', textContent: text });

// An entry as the web chart lists it: its name in bold, then what follows it, then its tag.
function entries(section, joiner, tone) {
  if (section.empty) return [muted(section.empty)];
  return [el('ul', { className: 'sc-list' }, ...section.items.map((item) => el('li', {},
    el('span', { className: 'sc-list__main' },
      el('strong', { textContent: item.main }),
      ...(item.detail ? [`${joiner}${item.detail}`] : []),
      ...(item.tag ? [' ', el('span', { className: `sc-tag sc-tag--${tone}`, textContent: item.tag })] : [])))))];
}

function sections(chart) {
  const vitals = chart.vitalsEmpty ? [muted(chart.vitalsEmpty)] : [el('ul', { className: 'sc-list' },
    ...chart.vitals.map((vital) => el('li', {},
      el('strong', { textContent: vital.name }), ` ${vital.value}`,
      ...vital.flags.flatMap((flag) => [' ', el('span', { className: 'sc-tag sc-tag--warning', textContent: flag })]),
      ...(vital.direction ? [' ', trend(vital)] : []),
      ' ', el('span', { className: 'sc-muted', textContent: `· ${clinicTime(vital.takenAt, zone, false)}` }))))];
  return [
    el('div', { className: 'sc-chart__col' },
      panel('allergies', 'Allergies', ...entries(chart.allergies, ': ', 'danger')),
      panel('medications', 'Medications', ...entries(chart.medications, ': ', 'warning')),
      panel('diagnoses', 'Diagnoses', ...entries(chart.diagnoses, ' ', 'warning')),
      panel('vitals', 'Vital signs', ...vitals)),
    el('div', { className: 'sc-chart__col' },
      panel('notes', 'Clinical notes', ...notes(chart))),
    visits(chart),
  ];
}

// Up or down against the reading before (step 9b), in a shape and in words.
function trend(vital) {
  const mark = el('span', { className: 'sc-trendmark' },
    withAttributes(el('span', { textContent: vital.direction === 'up' ? '▲' : '▼' }), { 'aria-hidden': 'true' }),
    el('span', { className: 'sc-visually-hidden', textContent: vital.directionWords }));
  mark.dataset.direction = vital.direction;
  return mark;
}

// Signed notes, read-only, each with its addenda in the order they were signed.
function notes(chart) {
  if (chart.notesEmpty) return [muted(chart.notesEmpty)];
  const part = (title, text) => [el('h4', { textContent: title }), el('p', { className: 'sc-note__text', textContent: text })];
  return [el('h3', { textContent: 'Signed notes' }), ...chart.notes.map((note) => withAttributes(el('details', { className: 'sc-result desktop-note' },
    el('summary', { textContent: [`Signed note · ${clinicTime(note.signedAt, zone)}`, note.signer, note.addendaCount].filter(Boolean).join(' · ') }),
    ...note.parts.flatMap(({ title, text }) => part(title, text)),
    ...note.addenda.flatMap((addendum) => part(`${addendum.label} · ${clinicTime(addendum.signedAt, zone)}`, addendum.text)),
    ...(note.sensitiveAddenda ? [muted(note.sensitiveAddenda)] : [])),
  // Which note it is, to keep it open across a redraw (drawChart).
  { 'data-note': `${note.signedAt} ${note.signer}` }))];
}

function visits(chart) {
  const content = chart.visitsEmpty ? [muted(chart.visitsEmpty)] : [el('div', { className: 'sc-table-wrap' },
    el('table', { className: 'sc-table' },
      el('thead', {}, el('tr', {}, ...['Date', 'Reason', 'Blood pressure', 'Heart rate'].map((heading) => el('th', { textContent: heading })))),
      el('tbody', {}, ...chart.visits.map((visit) => el('tr', {},
        el('td', { className: 'sc-table__mono', textContent: clinicTime(visit.periodStart, zone, false) }),
        el('td', { textContent: visit.reason ?? '' }),
        el('td', { textContent: visit.bloodPressure ?? '' }),
        el('td', { textContent: visit.heartRate ?? '' }))))))];
  const section = panel('visits', 'Recent visits', ...content);
  section.classList.add('sc-panel--wide');
  return section;
}

// Signed out: nothing of the last clinician's stays on the screen.
export function clearChart() {
  closeChart();
  shownChart = '';
  notice = null;
  drawBanner(null);
  byId('patient-actions').replaceChildren();
  byId('patient-chart').replaceChildren();
  byId('patient-sensitive').hidden = true;
  byId('patient-sensitive').replaceChildren();
  showNotice(byId('patient-notice'), null);
}
