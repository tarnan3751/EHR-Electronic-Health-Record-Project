// The app bar's connection status and account, the foot of the page, and the update notices.

import { byId, el, fillNotice, replaceChanged, setText } from './dom.js';
import { refresh, setAccount } from './state.js';
import { clinicClock, clinicZone } from './time.js';
import { call } from './tauri.js';
import { openViews } from './views.js';

function host(url) {
  try {
    return new URL(url).host;
  } catch {
    return url;
  }
}

// Whether something typed isn't saved yet: the notes editor says so with the event `swiftchart:unsaved` ({ unsaved }),
// whenever that changes. Meanwhile the foot says "Draft not saved." where it would say "All changes sent.". Forgotten at
// sign-out and under the lock (setUnsaved(false), sign-in.js and lock.js), when the screens that had it are closed or
// covered.
let unsaved = false;
let lastFoot = null;

export function setUnsaved(value) {
  unsaved = value;
  if (lastFoot) renderWaiting(...lastFoot);
}

document.addEventListener('swiftchart:unsaved', (event) => setUnsaved(Boolean(event.detail?.unsaved)));

// What's waiting to be sent, and while something typed isn't saved, that first: the foot's first words are always there,
// so the line never shifts. `clinical` is the drafts and recordings waiting (Offline charts counts them on its own
// line): while any wait, the foot doesn't say everything was sent.
function renderWaiting(waiting, clinical = 0) {
  lastFoot = [waiting, clinical];
  const sent = waiting > 0 ? `${waiting} ${waiting === 1 ? 'change' : 'changes'} not sent.`
    : clinical > 0 ? `${clinical} ${clinical === 1 ? 'draft or recording' : 'drafts or recordings'} waiting.`
      : unsaved ? '' : 'All changes sent.';
  setText(byId('waiting'), [unsaved ? 'Draft not saved.' : '', sent].filter(Boolean).join(' '));
}

// Why the last sync round didn't happen (Rust's status.problem), when it says more than the app bar's status: no band
// for "Offline." while the status says "Offline" (the older words, "Couldn't connect to …", are the same fact), and
// none signed out, when the sign-in card is all there is.
function syncProblem(status, signedIn, online) {
  if (!signedIn || !status.problem) return null;
  const sameAsStatus = !online && /^(Offline\.$|Couldn't connect to )/.test(status.problem);
  return sameAsStatus ? null : status.problem;
}

// The time a server was last asked is on the clinic's clock, labeled: the zone the sign-in named (status.clinicTimeZone),
// else `zone`, the offline charts' (view.chartsUpdated), else the latest answer's (time.js).
export function renderStatus(status, waiting, zone, clinical = 0) {
  const signedIn = status.account != null;
  const checked = status.checkedAt != null;
  const online = status.server != null;
  // A dot and the words (docs/brand: ConnectionStatus): the words always show, and the server is in mono.
  const connection = byId('connection');
  connection.classList.toggle('sc-conn--signedout', !signedIn);
  connection.classList.toggle('sc-conn--online', signedIn && checked && online);
  connection.classList.toggle('sc-conn--offline', signedIn && checked && !online);
  const words = !signedIn ? ['Signed out'] : !checked ? ['Connecting…'] : !online ? ['Offline']
    : ['Online', el('span', { className: 'desktop-conn__where' }, ': ', el('span', { className: 'sc-conn__server', textContent: host(status.server) }))];
  // A live region: written only when its words change, so it isn't announced again after every sync round.
  // In a narrow window the server's name is left out of sight (app.css), read by a screen reader and in the tooltip.
  replaceChanged(connection, JSON.stringify([signedIn, checked, online, status.server]),
    el('span', { className: 'sc-conn__dot' }), el('span', { title: signedIn && checked && online ? `Online: ${host(status.server)}` : '' }, ...words));

  renderWaiting(waiting, clinical);
  setText(byId('checked'), checked ? `Checked at ${clinicClock(status.checkedAt, status.clinicTimeZone ?? zone ?? clinicZone())}.` : '');
  fillNotice(byId('sync-problem'), 'Not synced.', syncProblem(status, signedIn, online), 'warning');
  byId('open-browser').hidden = !online;
  // Signed out, the screen is the sign-in card alone (docs/brand: Desktop app): no foot, and nothing to sync.
  byId('foot').hidden = !signedIn;
  byId('sync-now').hidden = !signedIn;
}

export function renderVersion(version) {
  byId('version').textContent = `SwiftChart ${version}.`;
}

// An update (src-tauri/src/updates.rs), which the Rust side gives only while the window is unlocked and nothing is
// recording: offered, downloading, ready for a restart, or not installed. Each notice starts with its state word.
const updateWords = {
  offered: (update) => ['Update available.', ` SwiftChart ${update.version}.`],
  downloading: (update) => ['Downloading.', ` SwiftChart ${update.version}.`],
  ready: (update) => ['Ready to install.', ` SwiftChart ${update.version}. Save what you're typing before you restart.`],
  failed: (update) => ['Not installed.', ` ${update.problem}`],
};

export function renderUpdate(update) {
  byId('update').hidden = !update;
  if (!update) return;
  const [state, words] = updateWords[update.state](update);
  const text = byId('update-text');
  text.className = `sc-notice sc-notice--${update.state === 'failed' ? 'warning' : 'info'}`;
  text.replaceChildren(el('span', { className: 'sc-notice__state', textContent: state }), words);
  byId('update-accept').hidden = update.state !== 'offered';
  byId('update-dismiss').hidden = update.state !== 'offered' && update.state !== 'failed';
  byId('update-restart').hidden = update.state !== 'ready';
}

byId('update-accept').addEventListener('click', async () => {
  await call('accept_update');
  refresh();
});
byId('update-dismiss').addEventListener('click', async () => {
  await call('dismiss_update');
  refresh();
});
byId('update-restart').addEventListener('click', () => call('restart_for_update'));

// Who is signed in, in the app bar; signed out, the sign-in form instead. Which views are offered follows, by the
// account's roles as the lock's view gives them (views.js).
export function renderAccount(account, lock) {
  const signedIn = account != null;
  setAccount(account);
  byId('account').hidden = !signedIn;
  byId('account-name').textContent = account ?? '';
  byId('sign-in').hidden = signedIn;
  openViews(signedIn, { clinician: lock.clinician, admin: lock.admin });
}

byId('open-browser').addEventListener('click', () => call('open_in_browser'));
byId('sync-now').addEventListener('click', () => call('sync_now'));
