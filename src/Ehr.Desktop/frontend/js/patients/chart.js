// The Patients view's chart screen, read-only, as the web chart shows it (Chart.cshtml, _PatientBanner.cshtml): the
// banner, then Allergies, Medications, Diagnoses and Vital signs, Clinical notes, and Recent visits. Drawn at once from
// what is kept, then asked of the server when the chart opens or Refresh is pressed, never from a redraw. The words are
// the Rust side's (patients.rs); times are written here, on the clinic's clock.

import { ask, busy, failureNotice } from '../admin/common.js';
import { button, byId, el } from '../dom.js';
import { locked } from '../state.js';
import { call, listen } from '../tauri.js';
import { actionButtons, closeChartAction, setChartHost } from './actions.js';
import { drawReason, panelButton, showEmergencyBanner } from './emergency.js';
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
// The chart open only under emergency access: { until, untilMs }, while it is. Such a chart is never kept: the Rust side
// holds it for this open only (patients.rs), and the page draws it only from what Rust holds. When Rust holds nothing
// (the access ended, the window locked, a sign-out), or the access's end passes by this computer's clock, or the
// person goes back, leaves the view or opens another chart, the whole chart is emptied at once, before anything is
// asked. Nothing asks the server again on its own: once per thing the person does.
let emergency = null;
let emergencyEnds = null;
// Moves on with each ask for a chart under emergency access, so Rust holds an answer only for the latest (patients.rs).
let emergencyAsks = 0;
// How many of the page's own asks for it are on their way: meanwhile, Rust holding nothing isn't the chart ending.
let emergencyAsking = 0;
// What #patient-chart shows in place of a chart, for the patient open: null (the chart), or "reason" (the Reason
// screen), "closed" or "failed". A redraw never touches it; only what the person does changes it.
let pane = null;
// A patient a search listed off the panel: asked for plainly first, and only when refused as not open, under
// emergency access (a chart on the panel is never asked for with it).
let breakGlassOnRefusal = false;
// Whether the chart shown is on the panel, as the last answer said, for "Add to my patients" or "Remove from my patients".
let onPanel = true;
// My patients asked of the server again, after the panel changed (view.js gives it).
let refreshPanelList = async () => {};
// Why the panel's change didn't happen, shown above the chart until the person does something else.
let panelProblem = null;
// After "Add to my patients" or "Remove from my patients", the panel's button keeps the focus through the redraws
// that follow, until the person moves it.
let focusPanelButton = false;

export function setPanelRefresh(given) {
  refreshPanelList = given;
}

const browserButton = (patient) =>
  button('Open in browser', () => call('open_patient_in_browser', { patient }), 'sc-btn sc-btn--compact');

function clearPanelProblem() {
  panelProblem?.remove();
  panelProblem = null;
}

// Opens `patient`'s chart: the kept copy at once, then the server's.
export async function openChart(patient) {
  leaveEmergency();
  clearPanelProblem();
  open = patient;
  notice = null;
  openInBrowser = false;
  shownChart = '';
  pane = null;
  onPanel = true;
  breakGlassOnRefusal = patient.onPanel === false;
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
  // A pane says whose chart it was: it goes with it.
  if (pane) {
    byId('patient-chart').replaceChildren();
    chartLayout();
  }
  pane = null;
  clearPanelProblem();
  leaveEmergency();
  closeChartAction();
}

// Empties everything that shows a chart: the banner's fields and allergies, the sections, the actions and the screen
// one opened, the notices, and what the module remembers of it.
function emptyChart() {
  closeChartAction();
  shownChart = '';
  showEmergencyBanner(null);
  for (const id of ['patient-name', 'patient-mrn', 'patient-born', 'patient-gender']) byId(id).textContent = '';
  byId('patient-allergies').replaceChildren();
  byId('patient-banner').hidden = true;
  byId('patient-actions').replaceChildren();
  byId('patient-chart').replaceChildren();
  chartLayout();
  byId('patient-sensitive').hidden = true;
  byId('patient-sensitive').replaceChildren();
  notice = null;
  openInBrowser = false;
  showNotice(byId('patient-notice'), null);
}

// No chart under emergency access any more: the Rust side drops what it held and any answer on its way, always, and a
// chart that was shown under it is emptied.
function leaveEmergency() {
  clearTimeout(emergencyEnds);
  call('forget_emergency_chart');
  if (emergency) emptyChart();
  emergency = null;
}

// The chart under emergency access ended (its end passed, the window locked, or Rust holds it no more): emptied at
// once, and in its place what happened, with the way to open it again, which asks the server once.
function endEmergency(why) {
  const patient = open;
  if (!emergency || !patient) return;
  leaveEmergency();
  showClosed(patient, why);
}

// The "Closed" or "Access ended" pane, saying whose chart it was, with "Open again", disabled while it asks.
function showClosed(patient, why) {
  const words = {
    ended: ['Access ended.', 'The emergency access to this chart has ended.'],
    locked: ['Closed.', 'A chart open under emergency access closes when the window locks.'],
  }[why] ?? ['Closed.', 'This chart is no longer open under emergency access.'];
  const again = button('Open again', () => busy(again, () => openEmergency(patient)), 'sc-btn sc-btn--compact');
  showPane('closed', [whose(patient), withAttributes(paneNotice(words[0], words[1], 'info'), { role: 'status' }), el('div', { className: 'sc-actions' }, again)]);
}

// Whose chart a pane is about, as the list's row or the refused chart's banner showed them: never anything of a chart.
function whose(patient) {
  const who = el('p', {}, el('strong', { textContent: patient.name }));
  if (patient.mrn) who.append(` · MRN ${patient.mrn}`);
  if (patient.born) who.append(` · Born ${patient.born}`);
  who.dataset.whose = '';
  return who;
}

const paneNotice = (state, text, tone) =>
  el('p', { className: `sc-notice sc-notice--${tone}` }, el('span', { className: 'sc-notice__state', textContent: state }), ` ${text}`);

// Shows `content` in place of the chart, as `kind`; a redraw leaves it.
function showPane(kind, content) {
  pane = kind;
  const place = byId('patient-chart');
  // Full width, one thing under another, not the chart's columns.
  place.className = 'sc-stack sc-form--wide';
  place.replaceChildren(...content);
}

// The chart's own columns again, for a chart or nothing.
function chartLayout() {
  byId('patient-chart').className = 'sc-chart';
}

// The Reason page in place of the chart, with `above` (a notice) over it. Starting the access opens the chart, whatever
// redraws happened meanwhile; an unconfirmed start asks once whether the access exists.
function showReason(patient, above) {
  leaveEmergency();
  emptyChart();
  const place = el('div');
  showPane('reason', [whose(patient), ...(above ? [above] : []), place]);
  drawReason(place, patient, {
    started: () => (open === patient ? openEmergency(patient) : undefined),
    unknown: (why) => (open === patient ? openEmergency(patient, why) : undefined),
  });
}

// Asks once for the chart under emergency access: shown when an access of the clinician's is in force, the Reason
// screen when none is, or the panel chart when the patient turns out to be on the panel. `above`: a notice for the
// Reason screen, should it come to that.
async function openEmergency(patient, above) {
  if (open !== patient || locked || signingOut) return;
  clearPanelProblem();
  const mine = ++request;
  const asked = ++emergencyAsks;
  const refresh = byId('patient-refresh');
  const refreshHadFocus = document.activeElement === refresh;
  const wasShown = !!emergency;
  refresh.disabled = true;
  emergencyAsking++;
  let answer;
  try {
    answer = await ask('emergency_chart', { patient: patient.id, open: asked });
  } finally {
    emergencyAsking--;
    refresh.disabled = false;
  }
  if (mine !== request || open !== patient || asked !== emergencyAsks) return;
  const value = answer.value;
  if (value?.onPanel) {
    leaveEmergency();
    pane = null;
    onPanel = true;
    await drawChart(true);
    await refreshChart();
    return;
  }
  if (value?.chart && value.untilMillis > Date.now()) {
    pane = null;
    onPanel = false;
    emergency = { until: value.until, untilMs: value.untilMillis };
    zone = value.zone ?? zone;
    notice = null;
    openInBrowser = false;
    shownChart = '';
    clearTimeout(emergencyEnds);
    // The page ends the chart itself at the access's end, by this computer's clock, as Rust does.
    emergencyEnds = setTimeout(() => endEmergency('ended'), Math.min(Math.max(0, value.untilMillis - Date.now()), 2 ** 31 - 1));
    await drawChart();
    // Opened: the focus on the patient's name, as a chart that opens. Asked again (Refresh): back on Refresh, as on a
    // panel chart.
    if (refreshHadFocus) refresh.focus();
    else if (!wasShown && emergency && open === patient) byId('patient-name').focus();
    return;
  }
  if (value) {
    // In force by the server's clock, ended by this computer's: shown as ended, and nothing asks again.
    showReason(patient, withAttributes(paneNotice('Not opened.',
      "This computer's clock and the server's disagree: by this computer's clock the emergency access has already ended. Correct the clock, then try again.",
      'warning'), { role: 'alert' }));
    return;
  }
  if (answer.failed.kind === 'stopped') {
    // Locked, or closed, while it was on its way: nothing shown of it, and the way to open it again.
    leaveEmergency();
    emptyChart();
    showClosed(patient, 'locked');
    return;
  }
  if (answer.failed.kind === 'refused') {
    // Not open to this clinician: the Reason page.
    showReason(patient, above);
    return;
  }
  leaveEmergency();
  emptyChart();
  const why = failureNotice(answer.failed, 'Not opened.', () => openEmergency(patient));
  showPane('failed', why ? [why] : []);
}

// The chart from the store, or under emergency access from what Rust holds. `fresh` takes the kept copy's own notice,
// when it opens. Never over a pane.
export async function drawChart(fresh = false) {
  const patient = open;
  if (!patient || locked || signingOut || pane) return;
  let view;
  if (emergency) {
    if (Date.now() >= emergency.untilMs) {
      endEmergency('ended');
      return;
    }
    const held = await call('held_patient_chart', { patient: patient.id });
    if (open !== patient || !emergency || pane) return;
    if (!held?.chart) {
      // The page's own ask is on its way: what is shown stays until its answer.
      if (emergencyAsking > 0) return;
      endEmergency(locked ? 'locked' : 'gone');
      return;
    }
    view = { chart: held.chart, zone: held.zone, notice: null };
  } else {
    view = await call('patient_chart', { patient: patient.id });
    // An emergency chart opened meanwhile is drawn from what Rust holds, never from this.
    if (emergency || pane) return;
  }
  if (!view || open !== patient) return;
  showEmergencyBanner(emergency?.until, (until) => clinicTime(until, zone));
  zone = view.zone;
  if (fresh) notice = view.notice;
  drawNotice(patient);
  const shown = JSON.stringify(view.chart);
  if (shown === shownChart) return;
  shownChart = shown;
  drawBanner(view.chart);
  drawSensitive(view.chart);
  // The other screens about this patient (actions.js), offered once there is a chart to open them over, after the
  // panel's own button. A button in the row with the focus, or the panel's button just pressed, keeps it.
  const row = byId('patient-actions');
  const had = row.contains(document.activeElement) ? document.activeElement : null;
  const keepPanel = had?.dataset.panelChange !== undefined || (focusPanelButton && (!document.activeElement || document.activeElement === document.body));
  row.replaceChildren(...(view.chart ? [panelChange(patient), ...actionButtons()] : []));
  if (keepPanel) row.querySelector('[data-panel-change]')?.focus();
  else if (had) [...row.querySelectorAll('button')].find((b) => b.textContent === had.textContent)?.focus();
  chartLayout();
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
  // Refused as not open to this clinician: "Break the glass", as the web chart sends them to the Reason page.
  if (showNotice(place, notice, zone, openInBrowser) && openInBrowser) {
    place.append(' ', button('Break the glass', () => openEmergency(patient), 'sc-btn sc-btn--compact'), ' ', browserButton(patient.id));
  }
}

// "Add to my patients" or "Remove from my patients"; then the chart and My patients are asked of the server again.
// Emergency access is switched off before anything is awaited, so no redraw asks for a panel chart with it.
function panelChange(patient) {
  return panelButton(patient, onPanel && !emergency, async (changed) => {
    clearPanelProblem();
    focusPanelButton = true;
    onPanel = changed.onPanel;
    // Drawn again, whatever the chart says: its button changes.
    shownChart = '';
    if (changed.onPanel) {
      leaveEmergency();
      pane = null;
      await drawChart(true);
      await refreshChart();
    } else if (changed.emergencyAccess) {
      // Off the panel, an access still in force: the kept copy went (patients.rs); the chart under the access.
      emergency = null;
      await openEmergency(patient);
    } else {
      // Off the panel with no access in force: the server refuses the chart, which offers Break the glass.
      leaveEmergency();
      await refreshChart();
    }
    await refreshPanelList();
    if (changed.keptCopyProblem && open === patient) {
      clearPanelProblem();
      panelProblem = withAttributes(paneNotice('Removed from my patients.', changed.keptCopyProblem, 'warning'), { role: 'alert' });
      byId('patient-chart').before(panelProblem);
    }
    if (open === patient) byId('patient-actions').querySelector('[data-panel-change]')?.focus();
    // Any later redraw keeps it there only while nothing else took the focus.
    setTimeout(() => { focusPanelButton = false; }, 3000);
  }, async (why, reread) => {
    // Kept until the person does something else.
    clearPanelProblem();
    panelProblem = why;
    byId('patient-chart').before(why);
    if (reread) await (emergency ? openEmergency(patient) : refreshChart());
  });
}

// Asks the server for the chart open: when it opens, or Refresh is pressed. Under emergency access, or over a pane
// other than the Reason screen, the chart under the access is asked for again.
export async function refreshChart() {
  const patient = open;
  if (!patient || locked || signingOut) return;
  if (emergency || pane) {
    if (pane !== 'reason') await openEmergency(patient);
    return;
  }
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
      // A search listed them off the panel, and the plain chart was refused: under emergency access.
      if (breakGlassOnRefusal && openInBrowser) {
        breakGlassOnRefusal = false;
        notice = null;
        openInBrowser = false;
        await openEmergency(patient);
        return;
      }
      breakGlassOnRefusal = false;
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

// The lock (and a sign-out) close a chart under emergency access at once, as Rust drops it: nothing of it stays in the
// page under the lock, and after the unlock the person opens it again.
listen('lock', ({ payload }) => {
  if (payload?.state === 'locked' || payload?.state === 'signedOut') endEmergency('locked');
});
// And at once when the page itself covers the window ("Lock now", lock.js), before Rust's event comes.
new MutationObserver(() => {
  if (document.body.classList.contains('desktop-locked')) {
    endEmergency('locked');
    return;
  }
  // Unlocked with the focus nowhere (what had it went with the lock): the "Closed" pane's "Open again", or the open
  // chart's patient, as when it opens.
  setTimeout(() => {
    if (!open || (document.activeElement && document.activeElement !== document.body)) return;
    if (pane === 'closed') byId('patient-chart').querySelector('button')?.focus();
    else if (!pane && !byId('patient-screen').hidden) byId('patient-name').focus();
  });
}).observe(document.body, { attributes: true, attributeFilter: ['class'] });

byId('patient-refresh').addEventListener('click', refreshChart);
// The patient as the actions see them: off the panel while the chart is open only under emergency access.
setChartHost({ patient: () => open && { ...open, onPanel: onPanel && !emergency }, refresh: refreshChart });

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
