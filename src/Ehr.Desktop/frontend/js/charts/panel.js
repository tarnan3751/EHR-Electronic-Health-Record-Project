// The clinician's panel of offline charts: whether they can be opened, the list, Download my charts, and how old the
// copy is.

import { button, byId, el, setText } from '../dom.js';
import { locked } from '../state.js';
import { call } from '../tauri.js';
import { clinicTime } from '../time.js';
import { clearChart, openChart } from './chart.js';
import { offlineAvailable, selectedPatient, setOfflineAvailable } from './state.js';

const downloadPanel = byId('download-panel');
let offlineSigningOut = false;
let panelRequest = 0;
// When the offline charts were last downloaded (view.chartsUpdated), and how many there are.
let chartsUpdated = null;
let panelSize = 0;

// While a sign-out is under way (sign-in.js), the offline charts stay closed whatever a redraw says.
export function setOfflineSigningOut(value) {
  offlineSigningOut = value;
}

export function renderOfflineAccess(available, signedIn) {
  if (offlineSigningOut) {
    available = false;
    signedIn = false;
  }
  byId('offline-sign-in').hidden = available || !signedIn;
  byId('offline-charts').hidden = !available;
  if (available === offlineAvailable) return;
  setOfflineAvailable(available);
  if (available) {
    loadPanel();
  } else {
    panelRequest++;
    panelSize = 0;
    byId('offline-panel').replaceChildren();
    byId('offline-panel').hidden = true;
    byId('no-charts').hidden = true;
    byId('offline-message').textContent = '';
    clearChart();
  }
}

async function loadPanel() {
  if (locked) return;
  const request = ++panelRequest;
  const panel = await call('offline_panel');
  if (!offlineAvailable || request !== panelRequest || !panel) return;
  panelSize = panel.length;
  renderChartsUpdated();
  const list = byId('offline-panel');
  // A redraw keeps the focus where it was: on the patient's button, or on Download my charts.
  const focused = list.contains(document.activeElement) ? document.activeElement.textContent : null;
  list.replaceChildren(...panel.map((patient) =>
    el('li', {}, button(`${patient.name} · MRN ${patient.mrn}`, () => openChart(patient.id), 'sc-btn sc-btn--quiet')),
  ));
  list.hidden = panel.length === 0;
  byId('no-charts').hidden = panel.length > 0;
  if (focused != null) [...list.querySelectorAll('button')].find((each) => each.textContent === focused)?.focus();
  if (selectedPatient && !panel.some((patient) => patient.id === selectedPatient)) clearChart();
}

// "Offline charts updated …", on the clinic's clock when the charts named it. Only Download my charts refreshes
// them, so this says how old the copy is; charts downloaded by a build that didn't record it say so.
export function chartsUpdatedText(updated) {
  if (updated) return `Offline charts updated ${clinicTime(updated.at, updated.clinicTimeZone)}.`;
  return panelSize ? 'Offline charts updated: date unknown.' : '';
}

export function setChartsUpdated(updated) {
  chartsUpdated = updated;
  renderChartsUpdated();
}

function renderChartsUpdated() {
  setText(byId('charts-updated'), chartsUpdatedText(chartsUpdated));
}

// The button is disabled while the charts download, which drops the focus from it: it is given back once the button
// can take it again, unless the person has moved it meanwhile. "Downloaded." is said by the status line beside it.
downloadPanel.addEventListener('click', async () => {
  downloadPanel.disabled = true;
  byId('offline-message').textContent = 'Downloading charts…';
  try {
    const answer = await call('download_panel');
    if (!offlineAvailable) return;
    byId('offline-message').textContent = answer === undefined ? 'Not downloaded.' : 'Downloaded.';
    if (answer !== undefined) await loadPanel();
  } finally {
    downloadPanel.disabled = false;
    if (document.activeElement === document.body && !downloadPanel.closest('[hidden]')) downloadPanel.focus();
  }
});
