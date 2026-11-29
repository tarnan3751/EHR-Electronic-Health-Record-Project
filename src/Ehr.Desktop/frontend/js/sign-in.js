// Signing in, with both factors, and signing out, from the app bar or the lock.

import { byId, show } from './dom.js';
import { renderOfflineAccess, setOfflineSigningOut } from './charts/panel.js';
import { applyLock } from './lock.js';
import { setPatientsSigningOut } from './patients/view.js';
import { refresh } from './state.js';
import { host } from './status.js';
import { call, invoke, setSignedOut } from './tauri.js';
import { setViewsSigningOut } from './views.js';

// Why the kept sign-in was forgotten, if it was, and the servers the password goes to.
export function renderSignIn(view) {
  show(byId('sign-in-notice'), view.signedOutBecause);
  byId('sign-in-servers').textContent = `Signs in to: ${view.servers.map(host).join(', ')}`;
}

const signInForm = byId('sign-in');
signInForm.addEventListener('submit', async (event) => {
  event.preventDefault();
  const { email, password, code } = signInForm.elements;
  // One at a time: sending the same code again would count as another attempt.
  const submit = signInForm.querySelector('button');
  submit.disabled = true;
  try {
    await invoke('sign_in', { email: email.value, password: password.value, code: code.value });
    setSignedOut(false);
    signInForm.reset();
    show(byId('sign-in-problem'), null);
  } catch (problem) {
    show(byId('sign-in-problem'), String(problem));
  } finally {
    submit.disabled = false;
  }
  await refresh();
});

// Signing out closes the offline charts, and anything typed on them goes. The lock offers it too. Every view is cleared
// and hidden (views.js) before the server is asked, which can take a while, and so before the lock is taken away.
async function signOut() {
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
