// The Staff view, an administrator's, as the web's staff page (Areas/Clinical/Pages/Admin/Staff.cshtml): the accounts,
// with name, email, roles and status; for another account, a new setup link, the authenticator reset and disabling or
// enabling it, none of them for the administrator's own; a new account, whose one-time setup link is shown once; and
// for any account, their own included, its desktop sign-ins, a screen of this view (Admin/DesktopSignIns.cshtml) whose
// own words are the confirmation before revoking them. Asked of the server each time it's shown (common.js).

import { actions, byId, el, notice } from '../dom.js';
import { screens } from '../screens.js';
import { announced, ask, busy, cell, failureNotice, link, loading, showFields, table } from './common.js';

const section = byId('staff');
const notices = byId('staff-notices');
const list = byId('staff-list');
const form = byId('staff-new');
// Back from an account's desktop sign-ins, the list as it is now.
const staffScreens = screens(section, () => loadList());
let loads = 0;

// What the page says once something is done: a setup link, shown once, or the page's message.
function setupLinkNotice(state, setupLink) {
  const shown = announced(el('section', { className: 'sc-notice sc-notice--success', tabIndex: -1 },
    el('p', {}, el('span', { className: 'sc-notice__state', textContent: state }), ' Send this setup link to the person. It isn\'t shown again.'),
    el('p', { className: 'sc-copy', textContent: setupLink.link })), 'success');
  return shown;
}

const done = (message) => announced(notice('Done.', message, 'info'), 'success');

// Reads the list again and draws it. `focus` names the account and the action whose control should have the focus
// once it's drawn again, so a redraw keeps the keyboard where it was.
async function loadList(focus) {
  const load = ++loads;
  if (!list.firstChild) list.replaceChildren(loading());
  const { value: staff, failed } = await ask('admin_staff');
  if (load !== loads) return;
  form.hidden = !!failed;
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', () => loadList());
    if (shown) list.replaceChildren(shown);
    return;
  }
  list.replaceChildren(table('sc-staff', [['Name', 'sc-table__fit'], ['Email'], ['Roles', 'sc-table__fit'], ['Status', 'sc-table__fit'], ['', 'sc-table__actions']],
    staff.map(row)));
  if (focus) {
    const tr = list.querySelector(`tr[data-member="${focus.id}"]`);
    (tr?.querySelector(`[data-action="${focus.action}"]`) ?? tr?.querySelector('a, button'))?.focus();
  }
}

// Each row's actions on the right, on one line, as on the page: the link to the desktop sign-ins, the setup link as the
// one button with an edge, and the authenticator reset and the account switch quiet. Each says whose it is.
function row(member) {
  const control = (words, action, className, run) => {
    const button = el('button', { type: 'button', className: `sc-btn sc-btn--compact ${className}`.trim(), textContent: words });
    button.dataset.action = action;
    button.setAttribute('aria-label', `${words}: ${member.displayName}`);
    button.addEventListener('click', () => busy(button, () => run(member)));
    return button;
  };
  const signIns = link('Desktop sign-ins', () => openSignIns(member));
  signIns.dataset.action = 'sign-ins';
  signIns.setAttribute('aria-label', `Desktop sign-ins: ${member.displayName}`);
  const buttons = [signIns];
  if (!member.own) {
    buttons.push(control('New setup link', 'setup-link', '', newSetupLink));
    if (member.authenticator) buttons.push(control('Reset authenticator', 'reset', 'sc-btn--quiet', (m) => act(m, 'admin_reset_authenticator', 'reset')));
    if (member.disabled) buttons.push(control('Enable account', 'switch', 'sc-btn--quiet', (m) => act(m, 'admin_enable', 'switch')));
    else buttons.push(control('Disable account', 'switch', 'sc-btn--quiet sc-btn--danger', (m) => act(m, 'admin_disable', 'switch')));
  }
  const tr = el('tr', {},
    cell('sc-table__fit', member.displayName),
    cell('', member.email),
    cell('sc-table__fit', member.roles.join(', ')),
    cell('', member.status),
    cell('sc-table__actions', actions(...buttons)));
  tr.dataset.member = member.id;
  return tr;
}

// What became of an action on an account: the page's message or a setup link, and the list again; a refusal in the
// server's words; one not confirmed as a warning, and the list again, to see whether it was done.
async function answered(member, action, answer, shown) {
  if (answer.value) {
    notices.replaceChildren(shown(answer.value));
  } else {
    const why = failureNotice(answer.failed, 'Not saved.', () => loadList());
    if (!why) return;
    notices.replaceChildren(why);
    if (answer.failed.kind !== 'unknown') return;
  }
  await loadList({ id: member.id, action });
}

async function act(member, command, action) {
  answered(member, action, await ask(command, { id: member.id }), (value) => done(value.message));
}

async function newSetupLink(member) {
  // The account's old password, if it had one, stops working; the link is the only way back in.
  answered(member, 'setup-link', await ask('admin_setup_link', { id: member.id }), (value) => setupLinkNotice('New setup link.', value));
}

form.addEventListener('submit', async (event) => {
  event.preventDefault();
  const { email, displayName, clinician, admin } = form.elements;
  const submit = form.querySelector('button');
  const answer = await busy(submit, () => ask('admin_create_staff', {
    email: email.value, displayName: displayName.value, clinician: clinician.checked, admin: admin.checked,
  }));
  const fields = answer.failed?.kind === 'refused' ? answer.failed.fields : {};
  const rest = showFields(form, fields);
  if (answer.value) {
    form.reset();
    const shown = setupLinkNotice('Account created.', answer.value);
    notices.replaceChildren(shown);
    shown.focus();
    await loadList();
    return;
  }
  if (Object.keys(fields).length) {
    notices.replaceChildren(...(rest ? [failureNotice({ ...answer.failed, words: rest }, 'Not saved.')] : []));
    (form.querySelector('[aria-invalid="true"]') ?? (fields.roles ? clinician : email)).focus();
    return;
  }
  const why = failureNotice(answer.failed, 'Not saved.', () => loadList());
  if (!why) return;
  notices.replaceChildren(why);
  if (answer.failed.kind === 'unknown') await loadList();
});

// An account's desktop sign-ins: how many haven't ended, what revoking loses, and revoking them all.
function openSignIns(member) {
  return staffScreens.open('desktop-sign-ins', (screen) => drawSignIns(screen, member.id, member.displayName));
}

async function drawSignIns(screen, id, name, before = []) {
  const head = [staffScreens.backLink('Back to staff'), el('h1', { tabIndex: -1, textContent: `Desktop sign-ins: ${name}` })];
  const { value: summary, failed } = await ask('admin_desktop_sign_ins', { id });
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', async () => {
      await drawSignIns(screen, id, name);
      screen.querySelector('h1').focus();
    });
    if (shown) screen.replaceChildren(...head, ...before, shown);
    return;
  }
  head[1].textContent = `Desktop sign-ins: ${summary.displayName}`;
  const body = el('div', { className: 'sc-desktop' });
  if (summary.unended === 0) {
    body.append(el('p', { className: 'sc-notice sc-notice--info' }, el('span', { className: 'sc-notice__state', textContent: 'No desktop sign-ins.' })));
  } else {
    const who = summary.displayName;
    body.append(
      el('p', { textContent: `${who} has ${summary.unended} active desktop ${summary.unended === 1 ? 'sign-in' : 'sign-ins'}.` }),
      el('section', { className: 'sc-notice sc-notice--warning' },
        el('p', {}, el('strong', { textContent: `Revoke ${who}'s desktop sign-ins?` }), ` ${summary.whatIsLost}`),
        el('p', { textContent: summary.revokeNow })),
      el('details', { className: 'sc-prose' }, el('summary', { textContent: 'More about revoking' }), el('ul', {},
        el('li', { textContent: 'Revoking is what deletes it. Disabling the account or resetting its password or authenticator deletes nothing.' }),
        el('li', { textContent: 'A computer that never connects again locks its data, and closes it 30 days after its last sign-in.' }),
        el('li', { textContent: 'They can sign in again afterwards, unless the account is disabled.' }))),
    );
    if (summary.notNow) {
      body.append(el('p', { className: 'sc-muted', textContent: summary.notNow }));
    } else {
      const revoke = el('button', { type: 'button', className: 'sc-btn sc-btn--danger', textContent: 'Revoke and delete' });
      revoke.addEventListener('click', () => busy(revoke, () => revokeAll(screen, summary)));
      body.append(actions(revoke, link('Cancel', () => staffScreens.back(), 'sc-btn')));
    }
  }
  screen.replaceChildren(...head, ...before, body);
}

// Revoked, back to the list with the page's message, as the page goes back to the staff page. Not confirmed, the
// count again, to see whether it was done.
async function revokeAll(screen, summary) {
  const { value: revoked, failed } = await ask('admin_revoke', { id: summary.id });
  if (revoked) {
    notices.replaceChildren(done(revoked.message));
    staffScreens.back();
    return;
  }
  const why = failureNotice(failed, 'Not saved.');
  if (!why) return;
  await drawSignIns(screen, summary.id, summary.displayName, [why]);
  screen.querySelector('h1').focus();
}

export const staffView = {
  id: 'staff',
  for: 'admin',
  // An administrator's sign-in opens here, as the web app opens on the staff page for one.
  start: true,
  open() {
    staffScreens.main();
    notices.replaceChildren();
    showFields(form);
    form.reset();
    form.hidden = true;
    list.replaceChildren();
    loadList();
  },
  close() {
    loads += 1;
    staffScreens.main();
    for (const part of [notices, list, section.querySelector('[data-screen="desktop-sign-ins"]')]) part.replaceChildren();
    form.reset();
  },
};
