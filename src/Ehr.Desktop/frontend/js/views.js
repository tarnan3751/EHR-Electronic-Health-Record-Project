// The views, chosen in the app bar as the web app's pages are (docs/brand: AppBar), and the navigation between them.
//
// To add a view:
//   1. In index.html, add its section (`<section id="…" hidden>` with an `<h1 tabindex="-1">`, focused when the view
//      opens) and its link in the app bar's nav (`<a class="sc-appbar__link" href="#…" data-view="…">`).
//   2. Write its module exporting its entry (all but `id` optional):
//        id             the section's id, the same as its link's data-view
//        for            'clinician' or 'admin' when only that role is offered it (an account with both has both)
//        render(view, signedIn)  called on every redraw with the Rust side's view (main.rs, `view`)
//        open()         called as the view comes into sight (a sign-in, the app bar) and when it is chosen again,
//                       to show its main screen; never by a redraw
//        shown()        called as the view comes into sight, but not when it is chosen again
//        close()        called at sign-out, to forget what it showed
//        leave()        called whenever the view shown changes, to stop what mustn't run out of sight
//        mayLeave()     awaited before the view shown changes, or is chosen again; false keeps it
//   3. Add one line to `views` below, in the order of the links.
// Under the lock none of these is called: unlocked, the view and the screen shown are as they were.
//
// A view with screens of its own holds each in its section as `<div data-screen="…">`, the first "main", and opens
// them with screens.js.
//
// A view's module never imports views.js or main.js: it asks for a redraw with refresh() and shows another view with
// showView(), both from state.js. A sign-in opens on the first view its account is offered.

import { auditView } from './admin/audit.js';
import { inboxView } from './inbox/view.js';
import { staffView } from './admin/staff.js';
import { chartsView } from './charts/view.js';
import { byId } from './dom.js';
import { setShowView } from './state.js';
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
// The view's title in sight: the h1 of the screen it shows (an inner screen, such as an offline chart, hides the
// list's and has its own).
const titleOf = (id) => [...byId(id).querySelectorAll('h1')].find((heading) => !heading.closest('[hidden]'));
const byViewId = (id) => views.find((view) => view.id === id);
let currentView = null;
let viewsOpen = false;
let roles = { clinician: true, admin: false };
// The view in sight, for open(); none while signed out.
let shownView = null;
// The view the app bar marks current while another's section is shown (showView's `current`), or null.
let markedView = null;

const offered = (view) => !view.for || roles[view.for];
const startView = () => views.find(offered).id;

function renderViews() {
  byId('views').hidden = !viewsOpen;
  for (const view of views) {
    const link = linkFor(view);
    const current = view.id === currentView;
    link.hidden = !offered(view);
    if (view.id === (markedView ?? currentView)) link.setAttribute('aria-current', 'page');
    else link.removeAttribute('aria-current');
    byId(view.id).hidden = !viewsOpen || !current || signingOut;
  }
  const showing = viewsOpen && !signingOut ? currentView : null;
  if (showing !== shownView) {
    shownView = showing;
    if (showing) {
      byViewId(showing).open?.();
      byViewId(showing).shown?.();
    }
  }
}

// Signed out, the page is the sign-in alone: no view, and no links to them. Signed in, each account is offered the
// views of its roles (LockView's clinician and admin, main.rs), and opens on the first of them: a clinician's on
// Patients, an administrator's on Inbox.
export function openViews(signedIn, accountRoles) {
  if (!signedIn) {
    if (viewsOpen) for (const view of views) view.close?.();
    currentView = null;
    markedView = null;
  }
  roles = { clinician: accountRoles.clinician, admin: accountRoles.admin };
  if (signedIn && !(currentView && offered(byViewId(currentView)))) currentView = startView();
  const opening = signedIn && !viewsOpen;
  viewsOpen = signedIn;
  renderViews();
  // A sign-in lands on its view's heading, as choosing a view in the app bar does. Under the lock the page is inert, and
  // the focus stays with the lock.
  if (opening) titleOf(currentView)?.focus();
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

// Shows `view` as its app bar link does, and gives whether it did. The view shown may keep the person where they are
// (mayLeave, optional): the Patients view's notes editor does while what is typed isn't saved.
async function choose(view, current = null) {
  const shownNow = byViewId(currentView);
  // Chosen again, a view with no screens of its own stays as it is.
  if (view.id === currentView && !view.open && !markedView && !current) return false;
  if (shownNow?.mayLeave && !(await shownNow.mayLeave())) return false;
  markedView = current && current !== view.id ? current : null;
  if (view.id === currentView) {
    // Chosen again: a view with screens of its own shows its main one.
    view.open?.();
    renderViews();
  } else {
    for (const each of views) each.leave?.();
    currentView = view.id;
    renderViews();
  }
  return true;
}

for (const view of views) {
  const link = linkFor(view);
  link.addEventListener('click', async (event) => {
    event.preventDefault();
    if (await choose(view)) titleOf(currentView)?.focus();
  });
}

// showView (state.js), for the modules below this one: the view by its id, the focus left to the caller, which opens a
// screen of its own on it (the inbox opens a chart's screen on Patients, keeping Inbox marked).
setShowView(async (id, { current }) => {
  const view = byViewId(id);
  return Boolean(view && viewsOpen && offered(view) && (await choose(view, current)));
});
