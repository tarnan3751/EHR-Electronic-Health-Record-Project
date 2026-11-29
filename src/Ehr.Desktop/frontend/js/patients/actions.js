// The chart's actions: what the other screens about one patient open from a chart in the Patients view (vital signs,
// orders, notes and the rest, each in a folder of its own beside this one's). A module registers an action once, when
// it loads (main.js imports it); the chart draws a button for each, and pressing one opens that module's screen in
// place of the chart, under the patient's banner, which stays, so who the screen is about is always in sight. Imports
// only dom.js: the chart gives itself as the host (chart.js), so neither imports the other's screens.
//
//   registerChartAction({ id, label, open, panel })
//     id      a name of its own, for openChartAction
//     label   the button's words, the web chart's for the same thing
//     open    (patient, screen, params) => …, called when the button is pressed: `patient` is { id, name, mrn, onPanel },
//             onPanel false for a chart open only under emergency access;
//             `params` is what openChartAction passed, or undefined
//     panel   optional: the chart panel the button belongs to (allergies, medications, diagnoses, vitals, notes or
//             visits); without one it goes in the row under the banner
//
//   screen, the place the action draws in:
//     element          an empty <div>, shown in place of the chart. Draw there, with a heading (an <h2 tabindex="-1">)
//                      to take the focus. It is emptied when the screen closes, the chart closes, another chart opens,
//                      the view is left or the person signs out, so nothing about a patient stays in the page.
//     backLink(words)  the way back to the chart for the screen's head (docs/brand: sc-back), "Back to chart" unless
//                      other words are given
//     close(options)   back to the chart, the focus on the patient's name; with { refresh: true } the chart is asked of
//                      the server again, as after a write that changed what it shows
//     isOpen()         false once this screen has closed or been replaced: an answer that arrives then is dropped,
//                      never drawn
//     beforeClose(ask) `ask()` is awaited before the screen closes by the chart's Back, another view or another
//                      action (mayCloseChartAction); a false keeps the screen. A sign-out doesn't ask

import { button, byId, el } from '../dom.js';

const actions = [];

// The chart, as chart.js gives it: the patient open (or null) and asking the server for the chart again.
let host = { patient: () => null, refresh: async () => {} };

// Moves on each time a screen opens or closes, so a screen knows when it is no longer the one shown.
let shown = 0;

export function registerChartAction(action) {
  actions.push(action);
}

export function setChartHost(given) {
  host = given;
}

// The buttons of a panel's actions, or, with no panel named, of the row under the banner.
export function actionButtons(panel) {
  return actions.filter((action) => action.panel === panel)
    .map((action) => button(action.label, () => open(action), 'sc-btn sc-btn--compact'));
}

// Opens the action named over the chart open now, with `params` for it: how one screen leads to another's, such as an
// inbox item to the result it is about. Returns whether there was such an action and a chart to open it over.
export function openChartAction(id, params) {
  const action = actions.find((each) => each.id === id);
  if (!action || !host.patient()) return false;
  open(action, params);
  return true;
}

// What the screen shown asks before it closes (screen.beforeClose): false keeps it, as the notes editor does while what
// is typed can't be saved. Asked by mayCloseChartAction.
let beforeClose = null;

// Whether the action's screen shown, if any, may close now: the chart's Back (view.js), another view (views.js) and
// another action ask first. A sign-out doesn't: everything goes then.
export async function mayCloseChartAction() {
  return beforeClose ? (await beforeClose()) !== false : true;
}

async function open(action, params) {
  if (!(await mayCloseChartAction())) return;
  const patient = host.patient();
  if (!patient) return;
  const mine = ++shown;
  beforeClose = null;
  const element = byId('patient-feature');
  element.replaceChildren();
  byId('patient-main').hidden = true;
  element.hidden = false;
  const screen = {
    element,
    isOpen: () => mine === shown,
    backLink(words = 'Back to chart') {
      const link = el('a', { className: 'sc-back', href: '#', textContent: words });
      link.addEventListener('click', (event) => {
        event.preventDefault();
        screen.close();
      });
      return el('div', { className: 'sc-pagehead' }, el('p', {}, link));
    },
    // `ask` is awaited before this screen closes, by the ways out above; false keeps it.
    beforeClose(ask) {
      if (mine === shown) beforeClose = ask;
    },
    async close({ refresh = false } = {}) {
      if (mine !== shown || !(await mayCloseChartAction()) || mine !== shown) return;
      closeChartAction();
      byId('patient-name').focus();
      if (refresh) await host.refresh();
    },
  };
  action.open({ id: patient.id, name: patient.name, mrn: patient.mrn, onPanel: patient.onPanel !== false }, screen, params);
}

// Closes whatever screen an action opened and empties it: the chart is shown again (chart.js calls this when the chart
// closes or another opens).
export function closeChartAction() {
  shown++;
  beforeClose = null;
  const element = byId('patient-feature');
  element.replaceChildren();
  element.hidden = true;
  byId('patient-main').hidden = false;
}
