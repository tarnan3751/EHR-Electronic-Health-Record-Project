// The Patients view, for the registry (views.js): a clinician's panel and search (list.js) and, an inner screen of it,
// one chart (chart.js), with the way back. The Rust side keeps what the server answers and shows it when none answers
// (src-tauri/src/patients.rs). The server is asked only when the view opens, a chart opens, a search runs or Refresh is
// pressed: never from a redraw, since the server records each read per patient.
//
// The inner screen: both screens are in the view's section, one shown. Opening a chart hides the list, as it was, and
// moves the focus to the chart's heading; Back shows the list again, as it was, with the focus on its heading, as
// views.js focuses a view's; leaving the view, or signing out, goes back to the list. The lock covers it as it is, so
// unlocking finds the same chart.

import { byId } from '../dom.js';
import { mayCloseChartAction } from './actions.js';
import { clearChart, closeChart, drawChart, openChart, setPanelRefresh } from './chart.js';
import { clearList, drawPanel, isSearching, refreshPanel } from './list.js';
import { setScreens, setSigningOut, signingOut } from './parts.js';

let onChart = false;

function showList(focus = true) {
  closeChart();
  onChart = false;
  byId('patient-screen').hidden = true;
  byId('patients-list').hidden = false;
  if (focus) byId('patients-list').querySelector('h1').focus();
}

function showChart(patient) {
  onChart = true;
  byId('patient-back').textContent = isSearching() ? 'Back to search' : 'Back to patients';
  byId('patients-list').hidden = true;
  byId('patient-screen').hidden = false;
  openChart(patient);
}

setScreens({ list: showList, chart: showChart });
// After "Add to my patients" or "Remove from my patients", My patients is asked of the server again.
setPanelRefresh(refreshPanel);
byId('patient-back').addEventListener('click', async (event) => {
  event.preventDefault();
  // A screen over the chart may keep it (patients/actions.js), as the notes editor does while its text isn't saved.
  if (await mayCloseChartAction()) showList();
});

let signedInBefore = false;

function clearAll() {
  showList(false);
  clearChart();
  clearList();
}

// Signing out (sign-in.js) clears the view before the server is asked, and until it answers, a redraw leaves it clear,
// as the offline charts are.
export function setPatientsSigningOut(value) {
  setSigningOut(value);
  if (value) clearAll();
}

export const patientsView = {
  id: 'patients-view',
  // An administrator's sign-in has no patients: neither the view nor its link. A clinician's opens here.
  for: 'clinician',
  start: true,
  async open() {
    showList(false);
    await drawPanel(true);
    await refreshPanel();
  },
  // Asked before another view is shown (views.js): a screen over the chart may keep the view (patients/actions.js).
  mayLeave() {
    return onChart ? mayCloseChartAction() : true;
  },
  leave() {
    if (onChart) showList(false);
  },
  // Signed out: nothing of the panel or a chart stays on the page.
  close() {
    showList(false);
    clearChart();
    clearList();
  },
  render(view, signedIn) {
    const clinician = signedIn && view.lock.clinician;
    if (!clinician || signingOut) {
      if (signedInBefore) clearAll();
      signedInBefore = false;
      return;
    }
    signedInBefore = true;
    if (byId('patients-view').hidden) return;
    if (onChart) drawChart();
    else drawPanel();
  },
};
