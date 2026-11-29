// The app bar's connection status and account, the foot of the page, and the update notices.

import { byId, el, show } from './dom.js';
import { refresh } from './state.js';
import { call } from './tauri.js';
import { openViews } from './views.js';

export function host(url) {
  try {
    return new URL(url).host;
  } catch {
    return url;
  }
}

export function renderStatus(status, waiting) {
  const signedIn = status.account != null;
  const checked = status.checkedAt != null;
  const online = status.server != null;
  // A dot and the words (docs/brand: ConnectionStatus): the words always show, and the server is in mono.
  const connection = byId('connection');
  connection.classList.toggle('sc-conn--signedout', !signedIn);
  connection.classList.toggle('sc-conn--online', signedIn && checked && online);
  connection.classList.toggle('sc-conn--offline', signedIn && checked && !online);
  const words = !signedIn ? ['Signed out'] : !checked ? ['Connecting…'] : !online ? ['Offline']
    : ['Online: ', el('span', { className: 'sc-conn__server', textContent: host(status.server) })];
  connection.replaceChildren(el('span', { className: 'sc-conn__dot' }), el('span', {}, ...words));

  byId('waiting').textContent =
    waiting === 0 ? 'All changes sent.' : `${waiting} ${waiting === 1 ? 'change' : 'changes'} not sent.`;
  byId('checked').textContent = checked ? `Checked at ${new Date(status.checkedAt).toLocaleTimeString()}.` : '';
  show(byId('sync-problem'), status.problem);
  byId('open-browser').hidden = !online;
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
  byId('account').hidden = !signedIn;
  byId('account-name').textContent = account ?? '';
  byId('sign-in').hidden = signedIn;
  openViews(signedIn, { clinician: lock.clinician, admin: lock.admin });
}

byId('open-browser').addEventListener('click', () => call('open_in_browser'));
byId('sync-now').addEventListener('click', () => call('sync_now'));
