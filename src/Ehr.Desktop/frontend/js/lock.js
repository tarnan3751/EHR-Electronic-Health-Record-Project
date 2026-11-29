// The lock (the expansion plan's step 19a; src-tauri/src/lock.rs decides when, and main.rs refuses the offline charts
// while it's up). Locked, the app bar and the page are inert and out of sight, kept exactly as they were, typed text,
// scroll and focus and all, and the lock panel fills the window; nothing under it redraws until it opens. Signing out
// from it is the one thing that clears the page (sign-in.js). After the remote wipe (step 20), the page shows only
// that everything here was deleted (showDeleted, below).

import { byId, el, fillNotice, replaceChanged, show, showFields } from './dom.js';
import { chartsUpdatedText } from './charts/panel.js';
import { locked, refresh, setLocked } from './state.js';
import { invoke } from './tauri.js';

const lockForm = byId('lock-form');
const warning = byId('lock-warning');
let focusBeforeLock = null;
let countdown = null;
// Whether the last sync round reached a server, for the words of the banner after the 12 hours.
let serverAnswered = false;
// The newest view of the lock shown (LockView.generation): an older one, computed before a lock, is dropped.
let lockGeneration = -1;
// Everything here was deleted (showDeleted): nothing else is ever shown again.
let deleted = false;

export function setServerAnswered(value) {
  serverAnswered = value;
}

// The lock's view from the Rust side (LockView in main.rs). Anything may lock the window, but only `uncover` may open
// it: the lock's own events, and the answers to unlocking, locking now and signing out (step 19a's final review). A
// view the page asked for along the way, such as the one with each redraw, never does.
export function applyLock(view, uncover = false) {
  if (deleted || view.generation < lockGeneration) return;
  lockGeneration = view.generation;
  renderSignInNeeded(view);
  if (view.state === 'locked') {
    closeWarning();
    if (!locked) lockWindow();
    renderLock(view);
    return;
  }
  if (locked) {
    if (!uncover) return;
    unlockWindow();
  }
  if (view.state === 'warning') openWarning(view);
  else closeWarning();
}

// applyLock with the right to open the window, and a redraw if it did.
export function applyLockAndRedraw(view) {
  const wasLocked = locked;
  applyLock(view, true);
  if (wasLocked && !locked) refresh();
}

function lockWindow() {
  setLocked(true);
  focusBeforeLock = document.activeElement;
  for (const part of [byId('app-bar'), byId('page')]) part.inert = true;
  document.body.classList.add('desktop-locked');
  byId('lock').hidden = false;
  lockForm.reset();
  showFields(lockForm, {});
  fillNotice(byId('lock-problem'), '', null);
  lockForm.elements.password.focus();
}

function unlockWindow() {
  setLocked(false);
  byId('lock').hidden = true;
  lockForm.reset();
  document.body.classList.remove('desktop-locked');
  for (const part of [byId('app-bar'), byId('page')]) part.inert = false;
  if (focusBeforeLock?.isConnected) focusBeforeLock.focus();
  focusBeforeLock = null;
}

// Why it locked, as the lock says it: each starts with its state word (docs/brand).
// Where the title already says it all, there is no notice.
const lockReasons = {
  idle: (view) => ['Locked.', ` Inactive for ${view.idleMinutes} minutes.`],
  started: () => ['Locked.', ''],
  asked: () => ['Locked.', ''],
  longest: () => ['Locked.', ' Your sign-in expired.'],
  wrongPasswords: () => ['Locked.', ' Too many wrong passwords.'],
  ended: () => ['Signed out.', ''],
  offlineEnded: () => ['Locked.', ' Offline access expired.'],
};

// What only the form can't say: offline, the password alone opens the offline charts, or for an account with none,
// the app.
const lockHow = {
  password: () => '',
  signIn: (view) => `Offline, your password alone opens ${view.clinician ? 'the offline charts' : 'SwiftChart'}.`,
  signedOut: () => '',
};

function renderLock(view) {
  const [state, words] = lockReasons[view.why](view);
  const why = byId('lock-why');
  why.className = `sc-notice sc-notice--${view.need === 'signedOut' ? 'warning' : 'info'}`;
  why.replaceChildren(el('span', { className: 'sc-notice__state', textContent: state }), words);
  why.hidden = !words;
  byId('lock-title').textContent = view.why === 'ended' ? 'Signed out' : 'Locked';
  show(byId('lock-how'), view.why === 'wrongPasswords'
    ? 'Sign in when the clinic\'s server can be reached.'
    : lockHow[view.need](view));
  const full = view.need !== 'password';
  byId('lock-code-field').hidden = !full;
  byId('lock-submit').textContent = full ? 'Sign in' : 'Unlock';
  byId('lock-account').textContent = view.account ?? 'a clinician';
  // How old the offline copy is, prominently when nothing will refresh it until a full sign-in: then a warning notice
  // whose state is the age itself ("Offline charts updated Nov 29, 2026 01:06 CST.").
  const updated = chartsUpdatedText(view.chartsUpdated);
  const charts = byId('lock-charts');
  if (full) {
    fillNotice(charts, '', updated, 'warning');
  } else {
    charts.className = 'sc-status';
    charts.hidden = !updated;
    replaceChanged(charts, updated, updated);
  }
}

// After the 12 hours, opened with the password alone: say a full sign-in is needed, and how old the charts are.
function renderSignInNeeded(view) {
  const needed = view.signInEnded && (view.state === 'unlocked' || view.state === 'warning');
  byId('sign-in-needed').hidden = !needed;
  if (!needed) return;
  byId('sign-in-needed-text').replaceChildren(
    el('span', { className: 'sc-notice__state', textContent: serverAnswered ? 'Sign in again.' : 'Offline.' }),
    serverAnswered ? ' Your sign-in expired.' : ' Sign in when the clinic\'s server can be reached.',
    ` ${chartsUpdatedText(view.chartsUpdated)}`,
  );
}

function openWarning(view) {
  byId('lock-warning-idle').hidden = view.last;
  byId('lock-warning-last').hidden = !view.last;
  byId('lock-stay').hidden = view.last;
  byId('lock-keep-working').hidden = !view.last;
  // The countdown is shown, not announced; the Rust side decides the end.
  const ends = Date.now() + view.left * 1000;
  const tick = () => {
    const left = Math.max(0, Math.round((ends - Date.now()) / 1000));
    const shown = `${Math.floor(left / 60)}:${String(left % 60).padStart(2, '0')}`;
    for (const place of warning.querySelectorAll('[data-countdown]')) place.textContent = shown;
  };
  tick();
  clearInterval(countdown);
  countdown = setInterval(tick, 1000);
  if (!warning.open) {
    warning.showModal();
    byId(view.last ? 'lock-keep-working' : 'lock-stay').focus();
  }
}

function closeWarning() {
  clearInterval(countdown);
  countdown = null;
  if (warning.open) warning.close();
}

// Activity: a key, a click or tap, the wheel or typing, never mouse movement; told to the Rust side at most once every
// 10 seconds, so the lock may come up to 10 seconds early.
let activityTold = 0;
for (const type of ['keydown', 'pointerdown', 'wheel', 'input']) {
  document.addEventListener(type, () => {
    if (locked || Date.now() - activityTold < 10_000) return;
    activityTold = Date.now();
    invoke('activity').catch(() => {});
  }, { capture: true, passive: true });
}

async function stay() {
  activityTold = Date.now();
  await invoke('activity');
  applyLock(await invoke('lock_state'));
}

byId('lock-stay').addEventListener('click', stay);
byId('lock-keep-working').addEventListener('click', stay);
warning.addEventListener('cancel', (event) => {
  event.preventDefault();
  stay();
});
byId('lock-now').addEventListener('click', async () => applyLockAndRedraw(await invoke('lock_now')));
byId('sign-in-now').addEventListener('click', async () => applyLockAndRedraw(await invoke('lock_now')));

// An administrator revoked this computer's sign-in, and the Rust side deleted everything SwiftChart kept here, then
// loaded this page again, so nothing it showed is kept (the expansion plan's step 20; src-tauri/src/wipe.rs). Only this
// fills the window, as the lock does, and quitting is all there is to do. `problem` says what couldn't be deleted:
// starting again finishes it.
export function showDeleted(problem) {
  deleted = true;
  setLocked(true);
  closeWarning();
  for (const part of [byId('app-bar'), byId('page')]) part.inert = true;
  document.body.classList.add('desktop-locked');
  byId('lock').hidden = true;
  byId('deleted-title').textContent = problem ? 'Not finished' : 'Deleted';
  byId('deleted-text').replaceChildren(
    el('span', { className: 'sc-notice__state', textContent: problem ? 'Not finished.' : 'Deleted.' }),
    problem
      ? ` An administrator revoked this computer's sign-in. Quit SwiftChart and open it again to finish deleting its data (${problem}).`
      : ' An administrator revoked this computer\'s sign-in. Unsent drafts and recordings are lost.',
  );
  byId('deleted').hidden = false;
  byId('quit').focus();
}

byId('quit').addEventListener('click', () => invoke('quit'));

lockForm.addEventListener('submit', async (event) => {
  event.preventDefault();
  // The page checks the password itself (the form is novalidate: WebKitGTK draws no bubble), in the sign-in pages'
  // words, the message under the field and the cursor in it.
  const empty = !lockForm.elements.password.value;
  showFields(lockForm, empty ? { password: ['Enter your password.'] } : {});
  if (empty) {
    fillNotice(byId('lock-problem'), '', null);
    lockForm.elements.password.focus();
    return;
  }
  const submit = byId('lock-submit');
  submit.disabled = true;
  try {
    const view = await invoke('unlock', { password: lockForm.elements.password.value, code: lockForm.elements.code.value });
    fillNotice(byId('lock-problem'), '', null);
    applyLockAndRedraw(view);
  } catch (problem) {
    lockForm.elements.password.value = '';
    // A passive alert: the focus goes back to the password, the field to fix.
    fillNotice(byId('lock-problem'), submit.textContent === 'Sign in' ? 'Not signed in.' : 'Not unlocked.', String(problem), 'danger');
    // What opens it may have changed: the code too, after the 12 hours.
    applyLock(await invoke('lock_state'));
    lockForm.elements.password.focus();
  } finally {
    submit.disabled = false;
  }
});

// Coming back to the window: the Rust side may have locked it meanwhile. Asking can only lock it.
const askLock = async () => applyLock(await invoke('lock_state'));
document.addEventListener('visibilitychange', () => {
  if (!document.hidden) askLock();
});
window.addEventListener('focus', askLock);
