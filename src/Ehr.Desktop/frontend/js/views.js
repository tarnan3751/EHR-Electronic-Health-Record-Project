// The views, chosen in the app bar as the web app's pages are (docs/brand: AppBar), and the navigation between them.
//
// To add a view:
//   1. In index.html, add its section (`<section id="…" hidden>` with an `<h1 tabindex="-1">`, focused when the view
//      opens) and its link in the app bar's nav (`<a class="sc-appbar__link" href="#…" data-view="…">`).
//   2. Write its module (a file, or a folder like charts/ for a view with several parts) exporting its entry:
//        id             the section's id, the same as its link's data-view
//        clinicianOnly  true when only a clinician's sign-in is offered it (optional)
//        render(view, signedIn)  called on every redraw with the Rust side's view (main.rs, `view`) (optional)
//        leave()        called whenever the view shown changes, whichever it was, to stop what mustn't run out of
//                       sight (optional)
//        open()         called when the view comes into sight: chosen in the app bar, or shown by a sign-in or the
//                       lock opening after one; never by a redraw (optional)
//   3. Add one line to `views` below, in the order of the links. The first is the one a clinician's sign-in opens on.
// A view's module imports only what's below it (state.js, tauri.js, dom.js, and its own folder), never views.js or
// main.js; it asks for a redraw with refresh() from state.js.

import { chartsView } from './charts/view.js';
import { byId } from './dom.js';
import { patientsView } from './patients/view.js';
import { quickTextView } from './quick-text.js';

export const views = [
  patientsView,
  chartsView,
  quickTextView,
];

const linkFor = (view) => byId('views').querySelector(`a[data-view="${view.id}"]`);
let currentView = views[0].id;
let viewsOpen = false;
let clinician = true;
// The view in sight, for open(); none while signed out.
let inSight = null;

const offered = (view) => !view.clinicianOnly || clinician;

function renderViews() {
  byId('views').hidden = !viewsOpen;
  for (const view of views) {
    const link = linkFor(view);
    const current = view.id === currentView;
    link.hidden = !offered(view);
    if (current) link.setAttribute('aria-current', 'page');
    else link.removeAttribute('aria-current');
    byId(view.id).hidden = !viewsOpen || !current;
  }
  const shown = viewsOpen ? currentView : null;
  if (shown !== inSight) {
    inSight = shown;
    views.find((view) => view.id === shown)?.open?.();
  }
}

// Signed out, the page is the sign-in alone: no view, and no links to them. An account that isn't a clinician's, an
// administrator's, is offered only the views open to everyone, and the page is the first of those.
export function openViews(signedIn, isClinician) {
  if (!signedIn) currentView = views[0].id;
  clinician = isClinician;
  if (signedIn && !offered(views.find((view) => view.id === currentView))) currentView = views.find(offered).id;
  viewsOpen = signedIn;
  renderViews();
}

for (const view of views) {
  const link = linkFor(view);
  link.addEventListener('click', (event) => {
    event.preventDefault();
    if (view.id === currentView) return;
    for (const each of views) each.leave?.();
    currentView = view.id;
    renderViews();
    byId(currentView).querySelector('h1').focus();
  });
}
