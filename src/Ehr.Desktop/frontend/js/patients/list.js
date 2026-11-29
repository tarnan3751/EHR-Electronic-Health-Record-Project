// The Patients view's list screen, as the web's patients page (Index.cshtml, _SearchResults.cshtml, _PatientTable.cshtml):
// My patients, drawn from what is kept and refreshed from the server only when the view opens or Refresh is pressed,
// and the search, submitted or as the person types. The words and the rules are the Rust side's (patients.rs).

import { button, byId, el } from '../dom.js';
import { locked } from '../state.js';
import { call } from '../tauri.js';
import { showChart, showNotice, signingOut, withAttributes } from './parts.js';

const form = byId('patient-search');
const results = byId('patients-results');
// The latest search: an answer to an earlier one is dropped.
let searchRequest = 0;
let typing = null;
// What the list shows: My patients, or a search's results.
let searching = false;
// What My patients says of itself: the last refresh's notice, or before one, how old the kept list is.
let panelNotice = null;
let panelZone = null;
let shownPanel = '';
// Whether My patients, as last drawn, listed anyone: kept, so a failed refresh says it shows the saved list.
let panelKept = false;
// Moves on when the screen is cleared at a sign-out, so an answer on its way then is dropped.
let generation = 0;

export const isSearching = () => searching;

// "Born" and the rest of a row, as _PatientTable lists it. In a search, a patient on the panel is marked "Yours" and
// opens here; one off it is "Restricted", and opens here under emergency access ("Break the glass", the Reason screen
// first unless an access of the clinician's is in force), or in the web app.
function table(patients, markPanel) {
  const row = (patient) => {
    const name = patient.onPanel
      ? [link(patient), ...(markPanel ? [' ', el('span', { className: 'sc-tag', textContent: 'Yours' })] : [])]
      : [patient.name, ' ', el('span', { className: 'sc-tag sc-tag--warning', textContent: 'Restricted' }), ' ',
        button('Break the glass', () => showChart(patient), 'sc-btn sc-btn--compact'), ' ',
        button('Open in browser', () => call('open_patient_in_browser', { patient: patient.id }), 'sc-btn sc-btn--compact')];
    return el('tr', {},
      el('td', { className: 'sc-table__fit' }, ...name),
      el('td', { className: 'sc-table__mono', textContent: patient.mrn }),
      el('td', { className: 'sc-table__mono', textContent: patient.born }));
  };
  return el('div', { className: 'sc-table-wrap' }, el('table', { className: 'sc-table sc-table--pick' },
    el('thead', {}, el('tr', {},
      el('th', { className: 'sc-table__fit', textContent: 'Name' }),
      el('th', { className: 'sc-table__fit', textContent: 'MRN' }),
      el('th', { textContent: 'Born' }))),
    el('tbody', {}, ...patients.map(row))));
}

function link(patient) {
  const a = el('a', { href: '#patients', textContent: patient.name });
  a.addEventListener('click', (event) => {
    event.preventDefault();
    showChart(patient);
  });
  return a;
}

const muted = (text) => el('p', { className: 'sc-muted', textContent: text });

// My patients from the store. `fresh` takes the kept list's own notice, when the view opens.
export async function drawPanel(fresh = false) {
  if (locked || signingOut) return;
  const asked = generation;
  const view = await call('patients_panel');
  if (!view || asked !== generation) return;
  panelZone = view.zone;
  if (fresh) panelNotice = view.notice;
  if (searching) return;
  panelKept = view.patients.length > 0;
  // Each redrawn only when it changed, so a redraw doesn't take the focus from a row.
  showNotice(byId('patients-notice'), panelNotice, panelZone);
  const shown = JSON.stringify([view.patients, view.more, view.empty]);
  if (shown === shownPanel) return;
  shownPanel = shown;
  results.replaceChildren(
    el('h2', { textContent: 'My patients' }),
    ...(view.empty ? [el('p', { className: 'sc-empty', textContent: view.empty })] : []),
    ...(view.patients.length ? [table(view.patients, false)] : []),
    ...(view.more ? [muted(view.more)] : []),
  );
}

// Asks the server for My patients: when the view opens, or Refresh is pressed, never from a redraw.
export async function refreshPanel() {
  if (locked || signingOut) return;
  const asked = generation;
  const refresh = byId('patients-refresh');
  const hadFocus = document.activeElement === refresh;
  refresh.disabled = true;
  try {
    const answer = await call('refresh_patients_panel');
    if (asked !== generation) return;
    if (answer) {
      panelNotice = answer.notice;
      panelZone = answer.zone ?? panelZone;
    } else {
      // The command failed, and call() says why in words the store's answer would clear, so the store isn't read:
      // the notice just no longer says a check is under way.
      panelNotice = panelKept
        ? { tone: 'warning', state: 'Not refreshed.', text: panelNotice?.at != null ? 'Showing the saved list from {at}.' : 'Showing the saved list.', at: panelNotice?.at ?? null }
        : { tone: 'danger', state: 'Not refreshed.', text: 'Select Refresh to try again.', at: null };
      if (!locked && !searching) showNotice(byId('patients-notice'), panelNotice, panelZone);
      return;
    }
  } finally {
    refresh.disabled = false;
    // Disabled, it lost the focus; it gets it back unless the person has moved it since.
    if (hadFocus && (!document.activeElement || document.activeElement === document.body)) refresh.focus();
  }
  await drawPanel();
}

function showPanel() {
  searching = false;
  shownPanel = '';
  return drawPanel();
}

async function search(live) {
  clearTimeout(typing);
  if (locked || signingOut) return;
  const request = ++searchRequest;
  const asked = generation;
  const { name, birthdate, mrn } = form.elements;
  const found = await call('search_patients', { name: name.value, birthdate: birthdate.value, mrn: mrn.value, live });
  if (!found || request !== searchRequest || asked !== generation) return;
  searching = true;
  shownPanel = '';
  showNotice(byId('patients-notice'), null);
  const offline = withAttributes(el('p'), { role: 'status' });
  showNotice(offline, found.notice);
  results.replaceChildren(
    ...(found.problems.length
      ? [withAttributes(el('ul', { className: 'sc-notice sc-notice--danger' }, ...found.problems.map((problem) => el('li', { textContent: problem }))), { role: 'alert' })]
      : []),
    ...(found.hint ? [muted(found.hint)] : []),
    ...(found.searched
      ? [
          el('h2', { textContent: 'Search results' }),
          ...(found.notice ? [offline] : []),
          ...(found.empty ? [el('p', { className: 'sc-empty', textContent: found.empty })] : []),
          ...(found.restricted
            ? [el('p', { className: 'sc-muted' }, el('span', { className: 'sc-tag sc-tag--warning', textContent: 'Restricted' }), ' Not one of your patients.')]
            : []),
          ...(found.patients.length ? [table(found.patients, true)] : []),
          ...(found.more ? [muted(found.more)] : []),
        ]
      : []),
  );
}

// As the person types: after a 300 ms pause, as the web's search waits; Enter or Search submits it.
form.addEventListener('input', () => {
  clearTimeout(typing);
  typing = setTimeout(() => search(true), 300);
});
form.addEventListener('submit', (event) => {
  event.preventDefault();
  search(false);
});
byId('search-clear').addEventListener('click', () => {
  clearTimeout(typing);
  searchRequest++;
  form.reset();
  showPanel();
  form.elements.name.focus();
});
byId('patients-refresh').addEventListener('click', async () => {
  await refreshPanel();
  // A search shown is asked again too, as the person sees it.
  if (searching) await search(false);
});
// No later date of birth than tomorrow, by this computer's clock: the server allows a day for the clinic's time zone.
// Set again as the form is used, before the browser checks it, since the window may stay open for days.
const setBirthdateLimit = () => {
  form.elements.birthdate.max = new Date(Date.now() + 86_400_000).toISOString().slice(0, 10);
};
setBirthdateLimit();
for (const type of ['focusin', 'pointerdown', 'keydown']) form.addEventListener(type, setBirthdateLimit, { capture: true });

// Signed out: nothing of the last clinician's stays on the screen.
export function clearList() {
  generation++;
  clearTimeout(typing);
  searchRequest++;
  searching = false;
  panelNotice = null;
  shownPanel = '';
  panelKept = false;
  form.reset();
  showNotice(byId('patients-notice'), null);
  results.replaceChildren();
}
