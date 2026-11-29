// The clinician's panel of offline charts: whether they can be opened, the list, Download my charts, and how old the
// copy is.

import { answerNotice, asAnswer, button, byId, el, focusAnswer, setText, stated } from '../dom.js';
import { locked } from '../state.js';
import { call, invoke } from '../tauri.js';
import { clinicTime } from '../time.js';
import { clearChart, listedName, openChart } from './chart.js';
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
    byId('download-answer').replaceChildren();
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
  // By family name where the kept charts name it ("Family, Given"), as the Patients list sorts; Rust lists them by
  // `name`, given name first.
  const sorted = [...panel].sort((a, b) => listedName(a).localeCompare(listedName(b)) || a.id.localeCompare(b.id));
  list.replaceChildren(...sorted.map((patient) => {
    const open = button(`${listedName(patient)} · MRN ${patient.mrn}`, () => openChart(patient.id), 'sc-btn sc-btn--quiet');
    open.dataset.patient = patient.id;
    return el('li', {}, open);
  }));
  list.hidden = panel.length === 0;
  byId('no-charts').hidden = panel.length > 0;
  if (focused != null) [...list.querySelectorAll('button')].find((each) => each.textContent === focused)?.focus();
  if (selectedPatient && !panel.some((patient) => patient.id === selectedPatient)) clearChart();
}

// "Offline charts updated …", on the clinic's clock when the charts named it, for the lock and the band after the
// sign-in's 12 hours. Only Download my charts refreshes them, so this says how old the copy is; charts downloaded by
// a build that didn't record it say so.
export function chartsUpdatedText(updated) {
  if (updated) return `Offline charts updated ${clinicTime(updated.at, updated.clinicTimeZone)}.`;
  return panelSize ? 'Offline charts updated: date unknown.' : '';
}

// The view's own line, under its title: "Downloaded Nov 29, 2026 12:48 CST." (the view's title already says what).
function downloadedText(updated) {
  if (updated) return `Downloaded ${clinicTime(updated.at, updated.clinicTimeZone)}.`;
  return panelSize ? 'Downloaded: date unknown.' : '';
}

export function setChartsUpdated(updated) {
  chartsUpdated = updated;
  renderChartsUpdated();
}

function renderChartsUpdated() {
  setText(byId('charts-updated'), downloadedText(chartsUpdated));
}

// The answer to Download my charts takes the focus (docs/brand: Notice): "Downloaded.", or "Not downloaded." and the
// Rust side's words ("Not downloaded. Offline."), said here once, not in the page's alert as well. While it works,
// the button is disabled and says so.
downloadPanel.addEventListener('click', async () => {
  const place = byId('download-answer');

  downloadPanel.disabled = true;
  downloadPanel.textContent = 'Downloading…';
  place.replaceChildren();
  let answer;
  try {
    await invoke('download_panel');
    answer = answerNotice('Downloaded.');
  } catch (problem) {
    const words = String(problem);
    answer = asAnswer(stated('Not downloaded.', words, words === 'Offline.' ? 'warning' : 'danger'));
  } finally {
    downloadPanel.disabled = false;
    downloadPanel.textContent = 'Download my charts';
  }
  if (!offlineAvailable) return;
  place.replaceChildren(answer);
  focusAnswer(place);
  await loadPanel();
});
