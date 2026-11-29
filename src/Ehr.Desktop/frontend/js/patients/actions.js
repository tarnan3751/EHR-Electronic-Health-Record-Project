// The chart's actions: what the other screens about one patient open from a chart in the Patients view (vital signs,
// orders, notes and the rest, each in a folder of its own beside this one's). A module registers an action once, when
// it loads (main.js imports it); the chart draws a link for each (what opens a screen is a link, docs/brand), and
// following one opens that module's screen in place of the chart, under the patient's banner, which stays, so who the
// screen is about is always in sight. The screen draws its own page head (backLink): the chart's is hidden meanwhile,
// so there is one way back on the page. Imports only dom.js: the chart gives itself as the host (chart.js), so neither
// imports the other's screens.
//
//   registerChartAction({ id, label, open, panel, needsPanel })
//     id      a name of its own, for openChartAction
//     label   the link's words, the web chart's for the same thing
//     open    (patient, screen, params) => …, called when the link is followed: `patient` is { id, name, mrn, onPanel },
//             onPanel false for a chart open only under emergency access;
//             `params` is what openChartAction passed, or undefined
//     panel   optional: the chart panel the link belongs to (allergies, medications, diagnoses, vitals, notes or
//             visits), drawn where the web chart has it (in the panel's head, or the vital signs' at its foot); without
//             one it goes in the chart's page head, with the chart's other screens; a panel the chart doesn't draw
//             (such as "requests") means no link at all: the screen opens only from another, with openChartAction
//     needsPanel optional: true for an action that only acts on a patient on the clinician's panel ("New order",
//             "Book appointment", "Issue an enrollment code"), whose link the web chart leaves out under
//             break-the-glass access (Chart.cshtml): the chart leaves it out then too. A screen that reads under the
//             access (Orders, Messages, People who can see this record, Pre-visit forms) has none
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

import { backLink, byId, link, pageHead } from '../dom.js';

const actions = [];

// The chart, as chart.js gives it: the patient open (or null), asking the server for the chart again, and what the chart
// does as a screen opens over it (its answers to what was done on it are over).
let host = { patient: () => null, refresh: async () => {}, opened: () => {} };

// Moves on each time a screen opens or closes, so a screen knows when it is no longer the one shown.
let shown = 0;

export function registerChartAction(action) {
  actions.push(action);
}

export function setChartHost(given) {
  host = given;
}

// The actions of a panel, or, with no panel named, those of the chart's page head, as { id, link(className) }: the link
// that opens the action's screen, 'sc-btn sc-btn--compact' in a panel's head, plain elsewhere. `emergency`: the chart is
// open only under break-the-glass access, and the actions that need the patient on the panel are left out.
export function chartActions(panel, { emergency = false } = {}) {
  return actions.filter((action) => action.panel === panel && !(emergency && action.needsPanel))
    .map((action) => ({ id: action.id, link: (className = '') => link(action.label, () => open(action), className) }));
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
  // The chart's answer to what was done on it last is over once another screen opens.
  byId('patient-answer').replaceChildren();
  host.opened?.();
  byId('patient-main').hidden = true;
  byId('patient-head').hidden = true;
  element.hidden = false;
  const screen = {
    element,
    isOpen: () => mine === shown,
    backLink(words = 'Back to chart') {
      return pageHead(backLink(words, () => screen.close()));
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
  byId('patient-head').hidden = false;
}
