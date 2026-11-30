// The views, chosen in the app bar as the web app's pages are (docs/brand: AppBar), and the navigation between them.
//
// To add a view:
//   1. In index.html, add its section (`<section id="…" hidden>` with an `<h1 tabindex="-1">`, focused when the view
//      opens) and its link in the app bar's nav (`<a class="sc-appbar__link" href="#…" data-view="…">`).
//   2. Write its module (a file, or a folder like charts/ for a view with several parts) exporting its entry:
//        id             the section's id, the same as its link's data-view
//        for            'clinician' or 'admin' when only that role's sign-in is offered it; an account with both
//                       roles has both (optional: everyone)
//        start          true when a sign-in opens on it: the first view offered with it, or else the first offered
//                       (optional)
//        render(view, signedIn)  called on every redraw with the Rust side's view (main.rs, `view`) (optional)
//        open()         called as the view comes into sight: shown by a sign-in or the lock opening after one, chosen
//                       in the app bar, or chosen again there, which shows its own screen again; never by a redraw
//                       (optional)
//        close()        called when the views close, at sign-out, to forget what it showed (optional)
//        leave()        called whenever the view shown changes, whichever it was, to stop what mustn't run out of
//                       sight (optional)
//        mayLeave()     awaited before the view shown changes, or is chosen again; false keeps it (optional)
//   3. Add one line to `views` below, in the order of the links.
// The lock covers the views and none of these is called: unlocked, the view and the screen shown are as they were.
//
// A view with screens of its own, such as an account's desktop sign-ins over the staff list, or an emergency access's
// review over the audit log or the inbox, holds each in its section as `<div data-screen="…">`, the first named
// "main", and opens them with screens.js, which gives each a way back to where the person was ("Back to …", focus on
// the screen's h1) and says how. Chosen in the app bar, such a view shows its main screen again (open(), above).
//
// A view's module imports only what's below it (screens.js, state.js, tauri.js, dom.js, and its own folder), never
// views.js or main.js; it asks for a redraw with refresh() from state.js.

import { auditView } from './admin/audit.js';
import { inboxView } from './inbox/view.js';
import { staffView } from './admin/staff.js';
import { chartsView } from './charts/view.js';
import { byId } from './dom.js';
import { patientsView } from './patients/view.js';
import { quickTextView } from './quick-text.js';
import { scheduleView } from './schedule/view.js';

// In the web app bar's order: the clinician's work, then the administrator's, then Quick text on the right.
export const views = [
  patientsView,
  scheduleView,
  chartsView,
  inboxView,
  staffView,
  auditView,
  quickTextView,
];

const linkFor = (view) => byId('views').querySelector(`a[data-view="${view.id}"]`);
const byViewId = (id) => views.find((view) => view.id === id);
let currentView = null;
let viewsOpen = false;
let roles = { clinician: true, admin: false };
// The view in sight, for open(); none while signed out.
let shownView = null;

const offered = (view) => !view.for || roles[view.for];
const startView = () => (views.find((view) => offered(view) && view.start) ?? views.find(offered)).id;

function renderViews() {
  byId('views').hidden = !viewsOpen;
  for (const view of views) {
    const link = linkFor(view);
    const current = view.id === currentView;
    link.hidden = !offered(view);
    if (current) link.setAttribute('aria-current', 'page');
    else link.removeAttribute('aria-current');
    byId(view.id).hidden = !viewsOpen || !current || signingOut;
  }
  const showing = viewsOpen && !signingOut ? currentView : null;
  if (showing !== shownView) {
    shownView = showing;
    if (showing) byViewId(showing).open?.();
  }
}

// Signed out, the page is the sign-in alone: no view, and no links to them. Signed in, each account is offered the
// views of its roles (LockView's clinician and admin, main.rs), and opens on its start: a clinician's on
// patients, an administrator's on Staff, as the web app opens on Patients or Staff.
export function openViews(signedIn, accountRoles) {
  if (!signedIn) {
    if (viewsOpen) for (const view of views) view.close?.();
    currentView = null;
  }
  roles = { clinician: accountRoles.clinician, admin: accountRoles.admin };
  if (signedIn && !(currentView && offered(byViewId(currentView)))) currentView = startView();
  const opening = signedIn && !viewsOpen;
  viewsOpen = signedIn;
  renderViews();
  // A sign-in lands on its view's heading, as choosing a view in the app bar does. Under the lock the page is inert, and
  // the focus stays with the lock.
  if (opening) byId(currentView).querySelector('h1')?.focus();
}

// While a sign-out is under way (sign-in.js): every view is emptied and hidden before the server is asked, which can
// take a while, and so before the lock is taken away, when it was asked for from the lock: nothing of the person who
// was signed in is on the page for whoever is at the computer. If the sign-out doesn't happen, the view shown opens
// again, and asks the server again.
let signingOut = false;

export function setViewsSigningOut(value) {
  signingOut = value;
  if (value) for (const view of views) view.close?.();
  renderViews();
}

for (const view of views) {
  const link = linkFor(view);
  link.addEventListener('click', async (event) => {
    event.preventDefault();
    // The view shown may keep the person where they are (mayLeave, optional): the Patients view's notes editor does while
    // what is typed isn't saved.
    const shownNow = byViewId(currentView);
    if (shownNow?.mayLeave && !(await shownNow.mayLeave())) return;
    if (view.id === currentView) {
      // Chosen again: a view with screens of its own shows its main one.
      if (!view.open) return;
      view.open();
    } else {
      for (const each of views) each.leave?.();
      currentView = view.id;
      renderViews();
    }
    byId(currentView).querySelector('h1').focus();
  });
}
