// The desktop screen, as native ES modules with no build step (index.html loads this one). It makes no network calls
// (AGENTS.md): it asks the Rust side through its commands (src-tauri/src/main.rs), and redraws when the Rust side says
// something changed. Phrases go in as text, never HTML. The lock covers it without clearing anything; Rust decides
// when (lock.js). After the remote wipe, it shows only that everything here was deleted.
//
// Imports go one way: a module imports only modules after it in this list, so there are no cycles.
//   main.js, sign-in.js, lock.js, status.js, views.js, chart-access/index.js, chart-access/forms.js,
//   chart-access/proxies.js, chart-access/enrollment.js, chart-access/common.js,
//   orders/view.js, orders/refill.js, orders/form.js, orders/discontinue.js, orders/results.js, orders/common.js,
//   inbox/view.js, inbox/messages.js, schedule/book.js, schedule/view.js, schedule/appointment.js, schedule/parts.js,
//   notes/notes.js, notes/editor.js, notes/review.js, notes/transcript.js, notes/forms.js,
//   patients/view.js, patients/list.js, patients/chart.js, patients/emergency.js, chart-editing/vitals.js,
//   chart-editing/lists.js, chart-editing/flow.js, patients/actions.js, patients/parts.js,
//   admin/staff.js, admin/audit.js, admin/inbox.js, admin/access.js, screens.js,
//   charts/view.js, charts/panel.js, charts/chart.js, charts/drafts.js, charts/recording.js, quick-text.js,
//   charts/state.js, state.js, tauri.js, time.js, dom.js
// The screens build their elements with dom.js (notices, page heads, fields, tags, tables, the banner and the trend
// chart: its head comment lists them) and write dates and times with time.js.
// Nothing imports main.js: a module that needs a redraw calls refresh() from state.js, which runs the one below, and
// charts/drafts.js and charts/recording.js show the chart again with reopenChart() from charts/state.js.

import { views } from './views.js';
// The chart's actions register as they load (patients/actions.js).
import './schedule/book.js';
// The chart's Notes action, registered as it loads (patients/actions.js).
import './notes/notes.js';
import { renderSignIn, renderStartFailure } from './sign-in.js';
import { applyLock, applyLockAndRedraw, setServerAnswered, showDeleted } from './lock.js';
import { renderAccount, renderStatus, renderUpdate, renderVersion } from './status.js';
import { holdLock } from './charts/recording.js';
// The chart's "Patient portal" actions, registered as the module loads (chart-access/index.js).
import './chart-access/index.js';
// The chart's orders, results and refill requests, registered as its actions when this loads.
import './orders/view.js';
import { locked, setRefresh } from './state.js';
import { call, invoke, listen, setOnStopped } from './tauri.js';
// The chart's vital signs and lists screens, which register their chart actions as they load.
import './chart-editing/vitals.js';
import './chart-editing/lists.js';

// Whether a view has been drawn since the page loaded.
let started = false;

async function refresh() {
  // Until the first view, a failure is the app not starting: said on the sign-in card (sign-in.js), not as a bare
  // alert over an empty window. After it, as any command's.
  const view = started ? await call('view') : await invoke('view').catch((problem) => {
    renderStartFailure(String(problem));
    return undefined;
  });
  if (view?.deleted) {
    showDeleted(view.deletedProblem);
    return;
  }
  if (view) {
    started = true;
    setServerAnswered(view.status.server != null);
    applyLock(view.lock);
    // Under the lock, and while a sign-in the server ended waits for the lock (after a recording), the page stays
    // exactly as it is, for the same clinician to come back to.
    if (locked || view.lock.sessionOver) return;
    const signedIn = view.status.account != null;
    renderStatus(view.status, view.waiting, view.chartsUpdated?.clinicTimeZone, view.clinicalWaiting ?? 0);
    renderVersion(view.version);
    renderUpdate(view.update);
    renderAccount(view.status.account, view.lock);
    renderSignIn(view);
    // Each view draws its part, in the registry's order (views.js).
    for (const each of views) each.render?.(view, signedIn);
  }
}

setRefresh(refresh);
setOnStopped(refresh);
listen('lock', ({ payload }) => applyLockAndRedraw(payload));
listen('changed', refresh);
// A page loaded again holds no recording.
holdLock(false);
refresh();
