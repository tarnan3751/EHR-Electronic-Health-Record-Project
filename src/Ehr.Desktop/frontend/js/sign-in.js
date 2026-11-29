// Signing in, with both factors, and signing out, from the app bar or the lock.

import { byId, fillNotice, focusAnswer } from './dom.js';
import { renderOfflineAccess, setOfflineSigningOut } from './charts/panel.js';
import { applyLock } from './lock.js';
import { setPatientsSigningOut } from './patients/view.js';
import { refresh } from './state.js';
import { setUnsaved } from './status.js';
import { call, invoke, setSignedOut } from './tauri.js';
import { setViewsSigningOut } from './views.js';

const signInForm = byId('sign-in');
let cardShown = false;

// Why the kept sign-in was forgotten, if it was ("Signed out. The servers changed since you signed in."), as a notice
// with its state. As the card comes into sight (at start, or at a sign-out), the cursor goes to Email, the first
// field (docs/brand: "focus starts in the first field"), unless the person has put it somewhere already.
export function renderSignIn(view) {
  fillNotice(byId('sign-in-notice'), 'Signed out.', view.signedOutBecause, 'warning');
  showCard();
}

function showCard() {
  const shown = !signInForm.hidden;
  if (shown && !cardShown && (document.activeElement === document.body || document.activeElement == null)) {
    byId('sign-in-email').focus();
  }
  cardShown = shown;
}

// The app couldn't start (the Rust side's view failed before anything was shown, such as this computer's data that
// can't be read): the sign-in card, with the Rust side's words under the state "Not signed in.", in place of a bare
// alert and nothing else. Signing in may still work; if not, it says why the same way.
export function renderStartFailure(words) {
  signInForm.hidden = false;
  fillNotice(byId('sign-in-problem'), 'Not signed in.', words, 'danger');
  showCard();
}

signInForm.addEventListener('submit', async (event) => {
  event.preventDefault();
  const { email, password, code } = signInForm.elements;
  // One at a time: sending the same code again would count as another attempt.
  const submit = signInForm.querySelector('button');
  submit.disabled = true;
  let failed = false;
  try {
    await invoke('sign_in', { email: email.value, password: password.value, code: code.value });
    setSignedOut(false);
    signInForm.reset();
    fillNotice(byId('sign-in-problem'), '', null);
  } catch (problem) {
    // The answer to the person's sign-in: it takes the focus (docs/brand: Notice), and isn't a live region.
    fillNotice(byId('sign-in-problem'), 'Not signed in.', String(problem), 'danger');
    failed = true;
  } finally {
    submit.disabled = false;
  }
  await refresh();
  if (failed) focusAnswer(byId('sign-in-problem'));
});

// Signing out closes the offline charts, and anything typed on them goes. The lock offers it too. Every view is cleared
// and hidden (views.js) before the server is asked, which can take a while, and so before the lock is taken away.
async function signOut() {
  setUnsaved(false);
  setOfflineSigningOut(true);
  renderOfflineAccess(false, false);
  setPatientsSigningOut(true);
  setViewsSigningOut(true);
  setSignedOut(true);
  try {
    await call('sign_out');
  } finally {
    setOfflineSigningOut(false);
    setPatientsSigningOut(false);
    setViewsSigningOut(false);
    // The answer to the sign-out the person asked for, so it may take the lock away.
    applyLock(await invoke('lock_state'), true);
    await refresh();
    // Signed out: the focus on the sign-in form's first field. Still signed in (the sign-out didn't happen): as it was.
    if (!signInForm.hidden) byId('sign-in-email').focus();
    else setSignedOut(false);
  }
}

byId('sign-out').addEventListener('click', signOut);
byId('lock-sign-out').addEventListener('click', signOut);
