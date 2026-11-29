// The Patients view's chart screen, as the web chart shows it (Chart.cshtml, _PatientBanner.cshtml): the banner, one
// page head under it (the way back, the chart's other screens, "Add/Remove from my patients" and Refresh), then the
// chart in the guide's three columns: Allergies, Medications, Diagnoses and Vital signs with their actions in the
// panels' heads; Clinical notes; Recent visits. Drawn at once from what is kept, then asked of the server when the chart
// opens, Refresh is pressed, or another screen wrote to it ('swiftchart:chart-changed'), never from a redraw. The words
// are the Rust side's (patients.rs); times are written here, on the clinic's clock.

import { ask } from '../admin/common.js';
import {
  actions, answerNotice, asAnswer, byId, cell, el, failureNotice, focusAnswer, liveNotice, link, muted, notice as standing,
  patientBanner, table, tag,
} from '../dom.js';
import { locked } from '../state.js';
import { call, listen } from '../tauri.js';
import { clinicDay, clinicTime } from '../time.js';
import { chartActions, closeChartAction, setChartHost } from './actions.js';
import { drawReason, panelButton, showEmergencyBanner } from './emergency.js';
import { showNotice, signingOut, withAttributes } from './parts.js';

// The patient open, as the list listed them, or null.
let open = null;
// What the chart says of itself: the last refresh's notice, or before one, how old the kept copy is.
let notice = null;
// Whether that notice answers the person's Refresh: then it is shown even when all is well ("Up to date."), and takes
// the focus. Otherwise a chart that is up to date says nothing, as the web chart says nothing.
let noticeAnswer = false;
let openInBrowser = false;
let zone = null;
// What the chart shown was drawn from (the chart and what the banner says of the access), and whether there is one.
let shownChart = '';
let chartShown = false;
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
// screen), "closed", "removed" or "failed". A redraw never touches it; only what the person does changes it.
let pane = null;
// A patient a search listed off the panel: asked for plainly first, and only when refused as not open, under
// emergency access (a chart on the panel is never asked for with it).
let breakGlassOnRefusal = false;
// Whether the chart shown is on the panel, as the last answer said, for "Add to my patients" or "Remove from my patients".
let onPanel = true;
// My patients asked of the server again, after the panel changed (view.js gives it).
let refreshPanelList = async () => {};

// The chart's lists, which are changed only for a patient on the clinician's panel: under break-the-glass access the
// chart offers no change to them, as the web chart offers none (no "Add …" in their panels, and not the lists' own
// screen, whose action is placed under the first column as the web places the lists' history).
const LISTS = ['allergies', 'medications', 'diagnoses'];
const LISTS_SCREEN = 'chart-lists';

export function setPanelRefresh(given) {
  refreshPanelList = given;
}

const openInBrowserLink = (patient) => link('Open in browser', () => call('open_patient_in_browser', { patient }));

// The answer to what the person just did on the chart, which takes the focus; none empties it.
function answer(...content) {
  const place = byId('patient-answer');
  place.replaceChildren(...content.filter(Boolean));
  focusAnswer(place);
}

const clearAnswer = () => byId('patient-answer').replaceChildren();

// Opens `patient`'s chart: the kept copy at once, then the server's.
export async function openChart(patient) {
  leaveEmergency();
  clearAnswer();
  open = patient;
  notice = null;
  noticeAnswer = false;
  openInBrowser = false;
  shownChart = '';
  chartShown = false;
  pane = null;
  onPanel = true;
  breakGlassOnRefusal = patient.onPanel === false;
  closeChartAction();
  drawBanner(null);
  drawHead(patient, null);
  byId('patient-chart').replaceChildren();
  chartLayout();
  drawSensitive(null);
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
  clearAnswer();
  leaveEmergency();
  closeChartAction();
}

// Empties everything that shows a chart: the banner, the head's actions, the sections, the screen one opened, the
// notices, and what the module remembers of it.
function emptyChart() {
  closeChartAction();
  shownChart = '';
  chartShown = false;
  showEmergencyBanner(null);
  hideBanner();
  drawHead(null, null);
  byId('patient-chart').replaceChildren();
  chartLayout();
  drawSensitive(null);
  notice = null;
  noticeAnswer = false;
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

// The "Closed" or "Break-the-glass access ended" pane, saying whose chart it was, with "Open chart". It comes without
// the person doing anything (the access's end, the lock), so it is announced, not focused.
function showClosed(patient, why) {
  const [state, text] = {
    ended: ['Break-the-glass access ended.', ''],
    locked: ['Closed.', 'The window locked.'],
  }[why] ?? ['Closed.', ''];
  let asking = false;
  const again = link('Open chart', async () => {
    if (asking) return;
    asking = true;
    try {
      await openEmergency(patient);
    } finally {
      asking = false;
    }
  });
  showPane('closed', [whose(patient), liveNotice(state, text, 'info'), actions(again)]);
}

// Whose chart a pane is about, as the list's row or the refused chart's banner showed them: never anything of a chart.
function whose(patient) {
  const who = el('p', {}, el('strong', { textContent: patient.name }));
  if (patient.mrn) who.append(` · MRN ${patient.mrn}`);
  if (patient.born) who.append(` · Born ${patient.born}`);
  who.dataset.whose = '';
  return who;
}

// Shows `content` in place of the chart, as `kind`; a redraw leaves it.
function showPane(kind, content) {
  pane = kind;
  // The Reason screen has nothing to refresh: it asks, and "Break the glass" opens the chart.
  byId('patient-refresh').hidden = kind === 'reason';
  const place = byId('patient-chart');
  // One thing under another, not the chart's columns.
  place.className = 'sc-stack';
  place.replaceChildren(...content);
}

// The chart's own columns again, for a chart or nothing.
function chartLayout() {
  byId('patient-chart').className = 'sc-chart';
  byId('patient-refresh').hidden = false;
}

// The Reason page in place of the chart, with `above` (a notice that answers what the person did, which then takes the
// focus) over it. Starting the access opens the chart, whatever redraws happened meanwhile; an unconfirmed start asks
// once whether the access exists.
function showReason(patient, above) {
  leaveEmergency();
  emptyChart();
  const place = el('div');
  showPane('reason', [whose(patient), ...(above ? [above] : []), place]);
  drawReason(place, patient, {
    started: () => (open === patient ? openEmergency(patient) : undefined),
    unknown: (why) => (open === patient ? openEmergency(patient, why) : undefined),
  });
  if (above) focusAnswer(above);
}

// "Removed from my patients." in place of the chart, when no access of the clinician's is in force: the answer, focused,
// with the ways on, "Add to my patients" (undoes it) and "Break the glass" (the Reason page, as the web chart sends
// them there). `problem`: the Rust side's words when the kept copy couldn't be removed from this computer.
function showRemoved(patient, problem) {
  showPane('removed', [whose(patient), removedNotice(problem),
    actions(panelChange(patient), link('Break the glass', () => openEmergency(patient)))]);
  focusAnswer(byId('patient-chart'));
}

const removedNotice = (problem) => answerNotice('Removed from my patients.', problem ?? '', problem ? 'warning' : 'success');

// Asks once for the chart under emergency access: shown when an access of the clinician's is in force, the Reason
// screen when none is, or the panel chart when the patient turns out to be on the panel. `above`: a notice for the
// Reason screen, should it come to that.
async function openEmergency(patient, above) {
  if (open !== patient || locked || signingOut) return;
  const mine = ++request;
  const asked = ++emergencyAsks;
  const refresh = byId('patient-refresh');
  const refreshHadFocus = document.activeElement === refresh;
  const wasShown = !!emergency;
  refresh.disabled = true;
  emergencyAsking++;
  let answered;
  try {
    answered = await ask('emergency_chart', { patient: patient.id, open: asked });
  } finally {
    emergencyAsking--;
    refresh.disabled = false;
  }
  if (mine !== request || open !== patient || asked !== emergencyAsks) return;
  const value = answered.value;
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
    noticeAnswer = false;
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
    showReason(patient, asAnswer(standing('Not opened.', "This computer's clock is wrong. Correct it, then try again.", 'warning')));
    return;
  }
  if (answered.failed.kind === 'stopped') {
    // Locked, or closed, while it was on its way: nothing shown of it, and the way to open it again.
    leaveEmergency();
    emptyChart();
    showClosed(patient, 'locked');
    return;
  }
  if (answered.failed.kind === 'refused') {
    // Not open to this clinician: the Reason page.
    showReason(patient, above);
    return;
  }
  leaveEmergency();
  emptyChart();
  // The answer to what the person did (opening the chart, Refresh): it takes the focus.
  const why = asAnswer(failureNotice(answered.failed, 'Not opened.', () => openEmergency(patient)));
  showPane('failed', why ? [why] : []);
  focusAnswer(byId('patient-chart'));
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
  zone = view.zone ?? zone;
  showEmergencyBanner(emergency?.until, (until) => clinicTime(until, zone));
  if (fresh) {
    notice = view.notice;
    noticeAnswer = false;
  }
  drawNotice(patient);
  const shown = JSON.stringify([view.chart, emergency?.until ?? null, onPanel, zone]);
  if (shown === shownChart) return;
  shownChart = shown;
  chartShown = !!view.chart;
  drawBanner(view.chart);
  drawSensitive(view.chart);
  drawHead(patient, view.chart);
  chartLayout();
  // The notes open, and the link or note with the focus, stay so.
  const chartPlace = byId('patient-chart');
  const opened = new Set([...chartPlace.querySelectorAll('details[open]')].map((note) => note.dataset.note));
  const focused = document.activeElement?.closest('#patient-chart details')?.dataset.note;
  const focusedLink = chartPlace.contains(document.activeElement) && document.activeElement.matches('a')
    ? [document.activeElement.closest('section, p')?.id ?? '', document.activeElement.textContent] : null;
  chartPlace.replaceChildren(...(view.chart ? sections(view.chart) : []));
  for (const note of chartPlace.querySelectorAll('details')) {
    if (opened.has(note.dataset.note)) note.open = true;
    if (focused !== undefined && note.dataset.note === focused) note.querySelector('summary').focus();
  }
  if (focusedLink) {
    [...chartPlace.querySelectorAll('a')].find((a) => (a.closest('section, p')?.id ?? '') === focusedLink[0] && a.textContent === focusedLink[1])?.focus();
  }
}

// The chart's own notice: how old the kept copy is while the server is asked, or what the server's answer was when it
// wasn't up to date; "Up to date." only as the answer to Refresh. Drawn again only when it changed, so a redraw doesn't
// take the focus from its links; `focus` (the answer to Refresh) gives it the focus.
function drawNotice(patient, focus = false) {
  const place = byId('patient-notice');
  const shown = notice && (noticeAnswer || notice.tone !== 'success') ? notice : null;
  if (noticeAnswer) {
    // The answer to the person's Refresh: focused, not a live region.
    place.removeAttribute('role');
    place.tabIndex = -1;
  } else {
    place.removeAttribute('tabindex');
    if (shown) place.setAttribute('role', shown.tone === 'warning' || shown.tone === 'danger' ? 'alert' : 'status');
  }
  // Refused as not open to this clinician: "Break the glass", as the web chart sends them to the Reason page.
  if (showNotice(place, shown, zone, [openInBrowser, noticeAnswer]) && shown && openInBrowser) {
    place.append(' ', link('Break the glass', () => openEmergency(patient)), ' ', openInBrowserLink(patient.id));
  }
  if (focus && shown) place.focus();
}

// "Add to my patients" or "Remove from my patients"; then the chart and My patients are asked of the server again, and
// the answer ("Added to my patients.", "Removed from my patients.") takes the focus, as the web's next page does.
// Emergency access is switched off before anything is awaited, so no redraw asks for a panel chart with it.
function panelChange(patient) {
  return panelButton(patient, onPanel && !emergency, async (changed) => {
    clearAnswer();
    onPanel = changed.onPanel;
    // Drawn again, whatever the chart says: the banner's "Yours" and the head's button change.
    shownChart = '';
    const problem = changed.keptCopyProblem;
    if (changed.onPanel) {
      leaveEmergency();
      pane = null;
      await drawChart(true);
      await refreshChart();
      await refreshPanelList();
      if (open === patient) answer(answerNotice('Added to my patients.'));
      return;
    }
    if (changed.emergencyAccess) {
      // Off the panel, an access still in force: the kept copy went (patients.rs); the chart under the access.
      emergency = null;
      await openEmergency(patient);
    } else {
      // Off the panel with no access in force: no chart to show, and the ways on.
      leaveEmergency();
      emptyChart();
      showRemoved(patient, problem);
    }
    await refreshPanelList();
    if (open !== patient) return;
    if (pane === 'removed') focusAnswer(byId('patient-chart'));
    else if (!pane) answer(removedNotice(problem));
  }, async (why, reread) => {
    // Kept until the person does something else.
    answer(why);
    if (reread) await (emergency ? openEmergency(patient) : refreshChart());
  });
}

// Asks the server for the chart open: when it opens, when Refresh is pressed (`person`: its answer takes the focus), or
// when another screen changed it. Under emergency access, or over a pane other than the Reason screen, the chart under
// the access is asked for again.
export async function refreshChart({ person = false } = {}) {
  const patient = open;
  if (!patient || locked || signingOut) return;
  if (person) clearAnswer();
  if (emergency || pane) {
    if (pane !== 'reason') await openEmergency(patient);
    return;
  }
  const mine = ++request;
  const refresh = byId('patient-refresh');
  const hadFocus = document.activeElement === refresh;
  refresh.disabled = true;
  let answered;
  try {
    answered = await call('refresh_patient_chart', { patient: patient.id });
    if (mine !== request || open !== patient) return;
    if (answered) {
      notice = answered.notice;
      noticeAnswer = person;
      openInBrowser = answered.openInBrowser;
      zone = answered.zone ?? zone;
      // A search listed them off the panel, and the plain chart was refused: under emergency access.
      if (breakGlassOnRefusal && openInBrowser) {
        breakGlassOnRefusal = false;
        notice = null;
        noticeAnswer = false;
        openInBrowser = false;
        await openEmergency(patient);
        return;
      }
      breakGlassOnRefusal = false;
    } else {
      // The command failed, and call() says why in words the store's answer would clear, so the store isn't read:
      // the notice just no longer says a check is under way.
      notice = chartShown
        ? { tone: 'warning', state: 'Not refreshed.', text: notice?.at != null ? 'Showing the chart as of {at}.' : 'Showing an older chart.', at: notice?.at ?? null }
        : { tone: 'danger', state: 'Not opened.', text: 'Select Refresh to try again.', at: null };
      noticeAnswer = person;
      openInBrowser = false;
      if (!locked) drawNotice(patient, person);
      return;
    }
  } finally {
    refresh.disabled = false;
    // Disabled, it lost the focus; it gets it back unless the person has moved it since (the answer to Refresh then
    // takes it from there).
    if (hadFocus && (!document.activeElement || document.activeElement === document.body)) refresh.focus();
  }
  // Unchanged, the store holds the chart drawn: only the notice is drawn again.
  if (answered.changed || !chartShown || emergency) await drawChart();
  else if (!locked && !signingOut && !pane) drawNotice(patient);
  if (person && open === patient && !pane) drawNotice(patient, true);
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
  // Unlocked with the focus nowhere (what had it went with the lock): the "Closed" pane's "Open chart", or the open
  // chart's patient, as when it opens.
  setTimeout(() => {
    if (!open || (document.activeElement && document.activeElement !== document.body)) return;
    if (pane === 'closed') byId('patient-chart').querySelector('.sc-actions a')?.focus();
    else if (!pane && !byId('patient-screen').hidden) byId('patient-name').focus();
  });
}).observe(document.body, { attributes: true, attributeFilter: ['class'] });

byId('patient-refresh').addEventListener('click', () => refreshChart({ person: true }));
// The patient as the actions see them: off the panel while the chart is open only under emergency access.
// A screen opened over the chart: the answer to Refresh ("Up to date.") is over, as any answer is with the next action;
// a notice that says how things stand (an older chart shown) stays.
setChartHost({
  patient: () => open && { ...open, onPanel: onPanel && !emergency },
  refresh: refreshChart,
  opened() {
    if (!noticeAnswer || !open) return;
    noticeAnswer = false;
    drawNotice(open);
  },
});

// Another screen wrote to the chart (an allergy saved, vital signs recorded: the chart-editing screens and the others
// send 'swiftchart:chart-changed' with { patient } after every write that succeeded). The chart behind the screen, and
// the banner over it, are asked of the server again at once, so the banner never shows an allergy list older than the
// screen's own; the screen stays open, and the focus where it is.
document.addEventListener('swiftchart:chart-changed', (event) => {
  const patient = event.detail?.patient;
  if (!open || pane || (patient != null && patient !== open.id)) return;
  refreshChart();
});

// The banner (dom.js patientBanner, as _PatientBanner.cshtml): from the chart kept, or, before one is, from the list's
// row, with no allergy area then (the page hasn't read them). "Yours" while the chart is on the clinician's panel, and
// the "Break-the-glass access until …" danger tag while it is open under that access. The name is the page's h1, which
// takes the focus as the chart opens.
function drawBanner(chart) {
  const who = chart ?? open;
  if (!who) {
    hideBanner();
    return;
  }
  const old = byId('patient-banner');
  const hadFocus = old.contains(document.activeElement);
  const allergies = chart && {
    items: chart.chips.map((chip) => ({ display: chip.main, reaction: chip.detail, high: chip.kind === 'high' })),
    status: chart.noChips?.kind === 'none' ? 'unknown' : 'none-known',
  };
  const banner = patientBanner({ name: who.name, mrn: who.mrn, born: who.born, gender: chart?.gender ?? '' },
    { level: 1, allergies, until: emergency ? clinicTime(emergency.until, zone) : null });
  banner.id = 'patient-banner';
  const name = banner.querySelector('.sc-banner__name');
  name.id = 'patient-name';
  name.tabIndex = -1;
  if (chart && onPanel && !emergency) name.after(' ', tag('Yours'));
  old.replaceWith(banner);
  if (hadFocus) name.focus();
}

// No banner: nothing of the last patient stays in the page. What replaces it (a pane, the list) says where the focus
// goes; after the lock, the unlock gives it (below).
function hideBanner() {
  const empty = withAttributes(el('section', { id: 'patient-banner', className: 'sc-banner', hidden: true }), { 'aria-label': 'Patient' });
  empty.append(el('h1', { id: 'patient-name', className: 'sc-banner__name', tabIndex: -1 }));
  byId('patient-banner').replaceWith(empty);
}

// The chart's page head: the screens opened from the chart that have no panel of their own here (Orders, Messages,
// Book appointment, Pre-visit forms, …: whatever the other modules registered, in their words) as a row of links, then
// "Add to my patients" or "Remove from my patients", which act at once (buttons). A link or button with the focus
// keeps it across the redraw.
function drawHead(patient, chart) {
  const had = document.activeElement;
  const links = byId('patient-links');
  const hadLink = links.contains(had) ? had.textContent : null;
  // Under break-the-glass access, only the screens that read under it (chartActions leaves out those that act).
  const offered = chart ? chartActions(undefined, { emergency: !!emergency }).filter((action) => action.id !== LISTS_SCREEN) : [];
  links.replaceChildren(...offered.map((action) => action.link()));
  links.hidden = !offered.length;
  if (hadLink !== null) [...links.querySelectorAll('a')].find((a) => a.textContent === hadLink)?.focus();
  const change = byId('patient-panel-change');
  const hadChange = change.contains(had);
  change.replaceChildren(...(chart && patient ? [panelChange(patient)] : []));
  if (hadChange) change.querySelector('button')?.focus();
}

// Sensitive items the server left out: never kept here, and shown only in the web app, where showing them is logged.
// The chart's commands can't ask for them (patient_chart and refresh_patient_chart take no such option), so the notice
// ends with "Open in browser" rather than the web's "Show sensitive items". The counting sentence is the Rust side's.
function drawSensitive(chart) {
  const place = byId('patient-sensitive');
  const hadFocus = place.contains(document.activeElement);
  place.hidden = !chart?.sensitive;
  if (!chart?.sensitive) {
    place.replaceChildren();
    return;
  }
  place.replaceChildren(el('span', { className: 'sc-notice__state', textContent: 'Sensitive items hidden.' }),
    ` ${chart.sensitive} `, openInBrowserLink(chart.id));
  if (hadFocus) place.querySelector('a').focus();
}

// A chart panel (docs/brand: the chart): its title, then its actions in its head (`head`, compact links), then what it
// lists, then `foot` (the way to a fuller screen, as a plain link).
function panel(key, title, content, { head = [], foot = [] } = {}) {
  const id = `patient-chart-${key}`;
  const section = el('section', { className: 'sc-panel', id: `${id}-panel` }, el('h2', { className: 'sc-panel__title', id, textContent: title }),
    ...(head.length ? [el('p', { className: 'sc-actions' }, ...head)] : []), ...content, ...foot);
  section.setAttribute('aria-labelledby', id);
  return section;
}

// The actions in a panel's head, as compact links: none for the lists under break-the-glass access. (The vital signs'
// action is a link at the panel's foot instead.)
function headActions(key) {
  if (emergency && LISTS.includes(key)) return [];
  return chartActions(key).map((action) => action.link('sc-btn sc-btn--compact'));
}

// An entry as the web chart lists it: its name in bold, then what follows it, then its tag.
function entries(section, joiner, tone) {
  if (section.empty) return [muted(section.empty)];
  return [el('ul', { className: 'sc-list' }, ...section.items.map((item) => el('li', {},
    el('span', { className: 'sc-list__main' },
      el('strong', { textContent: item.main }),
      ...(item.detail ? [`${joiner}${item.detail}`] : []),
      ...(item.tag ? [' ', tag(item.tag, tone)] : [])))))];
}

// The allergies, or what the chart says with none listed: "No known allergies." is a recorded fact, in the text's ink,
// as the web chart has it; "No allergy information recorded." is muted.
function allergies(chart) {
  if (!chart.allergies.empty) return entries(chart.allergies, ': ', 'danger');
  return [chart.noChips?.kind === 'none' ? muted(chart.allergies.empty) : el('p', { textContent: chart.allergies.empty })];
}

// The guide's three columns (sc-chart), in its order: the standing facts (with, under them, the way to the lists' own
// screen, where the web chart has the lists' history), then the notes; recent visits across the foot. The chart's
// answer carries no results, appointments, messages or portal (the web's third column), so the vital signs take the
// second column and the notes the third, and the chart uses the window's width.
function sections(chart) {
  const vitals = chart.vitalsEmpty ? [muted(chart.vitalsEmpty)] : [el('ul', { className: 'sc-list' },
    ...chart.vitals.map((vital) => el('li', {},
      el('strong', { textContent: vital.name }), ` ${vital.value}`,
      ...vital.flags.flatMap((flag) => [' ', tag(flag, 'warning')]),
      ...(vital.direction ? [' ', trend(vital)] : []),
      ' ', el('span', { className: 'sc-muted', textContent: `· ${clinicDay(vital.takenAt, zone)}` }))))];
  const lists = emergency ? [] : chartActions().filter((action) => action.id === LISTS_SCREEN);
  const wide = visits(chart);
  wide.classList.add('sc-panel--wide');
  return [
    el('div', { className: 'sc-chart__col' },
      panel('allergies', 'Allergies', allergies(chart), { head: headActions('allergies') }),
      panel('medications', 'Medications', entries(chart.medications, ': ', 'warning'), { head: headActions('medications') }),
      panel('diagnoses', 'Diagnoses', entries(chart.diagnoses, ' ', 'warning'), { head: headActions('diagnoses') }),
      ...lists.map((action) => el('p', { className: 'sc-chart__more', id: 'patient-chart-more' }, action.link()))),
    el('div', { className: 'sc-chart__col' },
      // The flowsheet is a way to a fuller page, at the panel's foot, as the web chart has it.
      panel('vitals', 'Vital signs', vitals, { foot: chartActions('vitals').map((action) => el('p', {}, action.link())) })),
    el('div', { className: 'sc-chart__col' },
      // Under break-the-glass access, the web chart's line in place of writing a note.
      panel('notes', 'Clinical notes', [...(emergency ? [muted('To write a note, add this patient to My patients.')] : []), ...notes(chart)],
        { head: emergency ? [] : headActions('notes') })),
    wide,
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

// Signed notes, read-only, each with its addenda in the order they were signed. A note's parts are labels within it,
// not headings: the chart's outline stops at h3.
function notes(chart) {
  if (chart.notesEmpty) return [muted(chart.notesEmpty)];
  const part = (title, text) => [el('p', { className: 'desktop-note__label', textContent: title }), el('p', { className: 'sc-note__text', textContent: text })];
  return [el('h3', { textContent: 'Signed notes' }), ...chart.notes.map((note) => withAttributes(el('details', { className: 'sc-result desktop-note' },
    el('summary', { textContent: [`Signed note · ${clinicTime(note.signedAt, zone)}`, note.signer, note.addendaCount].filter(Boolean).join(' · ') }),
    ...note.parts.flatMap(({ title, text }) => part(title, text)),
    ...note.addenda.flatMap((addendum) => part(`${addendum.label} · ${clinicTime(addendum.signedAt, zone)}`, addendum.text)),
    ...(note.sensitiveAddenda ? [muted(note.sensitiveAddenda)] : [])),
  // Which note it is, to keep it open across a redraw (drawChart).
  { 'data-note': `${note.signedAt} ${note.signer}` }))];
}

function visits(chart) {
  const content = chart.visitsEmpty ? [muted(chart.visitsEmpty)] : [table('', [['Date', 'sc-table__fit'], ['Reason'], ['Blood pressure'], ['Heart rate']],
    chart.visits.map((visit) => el('tr', {},
      cell('sc-table__mono', clinicDay(visit.periodStart, zone)),
      cell('', visit.reason ?? ''),
      cell('sc-table__mono', visit.bloodPressure ?? ''),
      cell('sc-table__mono', visit.heartRate ?? ''))))];
  return panel('visits', 'Recent visits', content, { head: headActions('visits') });
}

// Signed out: nothing of the last clinician's stays on the screen.
export function clearChart() {
  closeChart();
  shownChart = '';
  chartShown = false;
  notice = null;
  noticeAnswer = false;
  hideBanner();
  drawHead(null, null);
  byId('patient-chart').replaceChildren();
  drawSensitive(null);
  showNotice(byId('patient-notice'), null);
}
