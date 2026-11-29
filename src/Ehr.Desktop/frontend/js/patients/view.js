// The Patients view, for the registry (views.js): a clinician's panel and search (list.js) and, an inner screen of it,
// one chart (chart.js), with the way back. The Rust side keeps what the server answers and shows it when none answers
// (src-tauri/src/patients.rs). The server is asked only when the view opens, a chart opens, a search runs or Refresh is
// pressed: never from a redraw, since the server records each read per patient.
//
// The inner screen: both screens are in the view's section, one shown. Opening a chart hides the list, as it was, and
// moves the focus to the chart's heading (the patient's name); Back shows the list again, as it was. The list's focus
// starts in the search's Name field, as the web's patients page does (autofocus): when the view opens (views.js focuses
// its h1, which hands it on) and when Back returns to it. "/" outside a field goes to the Name field from anywhere in the
// view, as on the web (patient-search.js), going back from a chart first. Leaving the view, or signing out, goes back to
// the list. The lock covers it as it is, so unlocking finds the same chart.

import { byId } from '../dom.js';
import { showView } from '../state.js';
import { mayCloseChartAction } from './actions.js';
import { clearChart, closeChart, drawChart, openChart, setPanelRefresh } from './chart.js';
import { clearList, drawPanel, isSearching, refreshPanel } from './list.js';
import { setScreens, setSigningOut, signingOut } from './parts.js';

let onChart = false;
// The way back to the view the chart was opened from ({ words, go }: the inbox, an appointment), or null for a chart
// opened from the list. While there is one, the app bar keeps that view current (showView's `current`).
let cameFrom = null;

const nameField = () => byId('search-name');

function showList(focus = true) {
  closeChart();
  onChart = false;
  setCameFrom(null);
  byId('patient-screen').hidden = true;
  byId('patients-list').hidden = false;
  if (focus) nameField().focus();
}

function setCameFrom(back) {
  cameFrom = back;
  byId('patient-from').textContent = back?.words ?? '';
  byId('patient-from-line').hidden = !back;
}

function showChart(patient, { back = null } = {}) {
  setCameFrom(back);
  onChart = true;
  byId('patient-back').textContent = isSearching() ? 'Back to search' : 'Back to patients';
  byId('patients-list').hidden = true;
  byId('patient-screen').hidden = false;
  openChart(patient);
}

setScreens({ list: showList, chart: showChart });
// After "Add to my patients" or "Remove from my patients", My patients is asked of the server again.
setPanelRefresh(refreshPanel);
// Back to the list. From a chart opened from another view, the Patients view is chosen as in the app bar (its list,
// asked again), so the app bar no longer marks the view the chart came from.
async function toList(focus) {
  // A screen over the chart may keep it (patients/actions.js), as the notes editor does while its text isn't saved.
  if (!(await mayCloseChartAction())) return false;
  if (cameFrom) {
    setCameFrom(null);
    if (!(await showView('patients-view'))) return false;
  }
  showList(focus);
  return true;
}

byId('patient-back').addEventListener('click', (event) => {
  event.preventDefault();
  toList(true);
});
byId('patient-from').addEventListener('click', async (event) => {
  event.preventDefault();
  const back = cameFrom;
  if (back && (await mayCloseChartAction())) back.go();
});

// The view's title takes the focus when the view is chosen or a sign-in lands on it (views.js): the focus starts in the
// first field instead (docs/brand: "focus starts in the first field").
byId('patients-list').querySelector('h1').addEventListener('focus', () => nameField().focus());

// "/" (aria-keyshortcuts on the Name field and on "Back to patients"): to the search from anywhere in the view, when no
// field has the focus, nothing covers the window and no dialog is open. From a chart, or a screen over it, as "Back to
// patients" does: a screen that may keep the chart (the notes editor with unsaved text) is asked first.
document.addEventListener('keydown', async (event) => {
  if (event.key !== '/' || event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey) return;
  if (byId('patients-view').hidden || document.body.classList.contains('desktop-locked') || document.querySelector('dialog[open]')) return;
  const target = event.target;
  if (target instanceof HTMLElement && (target.isContentEditable || target.closest('input, textarea, select'))) return;
  event.preventDefault();
  if (onChart && !(await toList(false))) return;
  nameField().focus();
  nameField().select();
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
  // An administrator's sign-in has no patients: neither the view nor its link. A clinician's opens here, the first of
  // their links.
  for: 'clinician',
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
