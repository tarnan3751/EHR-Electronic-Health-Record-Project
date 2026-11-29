// The Staff view, an administrator's, as the web's staff page (Areas/Clinical/Pages/Admin/Staff.cshtml): the accounts,
// with name, email, roles and status; for another account, a new setup link, the authenticator reset and disabling or
// enabling it, none of them for the administrator's own; a new account, whose one-time setup link is shown once; and
// for any account, their own included, its desktop sign-ins, a screen of this view (Admin/DesktopSignIns.cshtml) whose
// own words are the confirmation before revoking them. Asked of the server each time it's shown (common.js).
//
// The two actions that lock someone out until they act ask first, in the row, saying what stops working beside the
// button that does it (docs/brand: "A consequence is said once, where the action is taken"): a new setup link for an
// account already set up, whose password stops working, and the authenticator reset. The rest act at once, as the
// page's do.

import {
  actions, answerNotice, asAnswer, busy, byId, cell, el, failureNotice, focusAnswer, link, loading, notice, showFields, table,
  title,
} from '../dom.js';
import { screens } from '../screens.js';
import { ask } from '../tauri.js';

const section = byId('staff');
const notices = byId('staff-notices');
const list = byId('staff-list');
const form = byId('staff-new');
// The form says what's missing beside each field (showFields), WebKitGTK showing no message of its own, and that it
// wasn't saved at its top.
form.noValidate = true;
const formNotice = el('div', { hidden: true });
form.querySelector('h2').after(formNotice);
// Shows `shown` at the form's top, or nothing (and no gap) without it.
function formSays(...shown) {
  formNotice.replaceChildren(...shown.filter(Boolean));
  formNotice.hidden = !formNotice.firstChild;
}
// Back from an account's desktop sign-ins, the list as it is now.
const staffScreens = screens(section, () => loadList());
let loads = 0;

// Shows `shown`, the answer to what the person just did, above the list, and gives it the focus.
function answer(shown) {
  notices.replaceChildren(...(shown ? [shown] : []));
  focusAnswer(notices);
}

// A setup link, shown once: what was done, whom to send it to, and the link, as the page shows it.
function setupLinkNotice(state, name, setupLink) {
  return asAnswer(el('section', { className: 'sc-notice sc-notice--success' },
    el('p', {}, el('span', { className: 'sc-notice__state', textContent: state }), ` Send this setup link to ${name}. It isn't shown again.`),
    el('p', { className: 'sc-copy', textContent: setupLink.link })));
}

// The page's message once an action is done, as the state alone: its first sentence the state, any second one (what to
// do next) after it.
function doneNotice(message) {
  const [, state, rest = ''] = /^(.*?\.)(?:\s+(.*))?$/s.exec(message ?? '') ?? [null, message, ''];
  return answerNotice(state, rest, 'success');
}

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
  // The page's columns: name, roles and status as wide as they are, the email taking the rest.
  list.replaceChildren(table('sc-staff', [['Name', 'sc-table__fit'], ['Email'], ['Roles', 'sc-table__fit'], ['Status', 'sc-table__fit'], ['', 'sc-table__actions']],
    staff.map(row)));
  if (focus) {
    const tr = list.querySelector(`tr[data-member="${focus.id}"]`);
    (tr?.querySelector(`[data-action="${focus.action}"]`) ?? tr?.querySelector('a, button'))?.focus();
  }
}

// An email that breaks only after its "@", never inside a word, where the column is narrow.
function email(address) {
  const at = address.indexOf('@');
  return at < 0 ? [address] : [address.slice(0, at + 1), el('wbr'), address.slice(at + 1)];
}

// Each row's actions on the right, on one line, as on the page: the link to the desktop sign-ins, the setup link as the
// one button with an edge, and the authenticator reset and the account switch quiet. Each says whose it is.
function row(member) {
  const td = cell('sc-table__actions');
  const control = (words, action, className, run) => {
    const button = el('button', { type: 'button', className: `sc-btn sc-btn--compact ${className}`.trim(), textContent: words });
    button.dataset.action = action;
    button.setAttribute('aria-label', `${words}: ${member.displayName}`);
    button.addEventListener('click', () => busy(button, () => run(member)));
    return button;
  };
  // The row's actions as they stand; drawn again when a second step is cancelled.
  const draw = () => {
    const signIns = link('Desktop sign-ins', () => openSignIns(member));
    signIns.dataset.action = 'sign-ins';
    signIns.setAttribute('aria-label', `Desktop sign-ins: ${member.displayName}`);
    const buttons = [signIns];
    if (!member.own) {
      buttons.push(member.setUp
        ? control('New setup link', 'setup-link', '', () => confirmStep(td, member, 'setup-link', 'New setup link', 'Their current password stops working.', draw, newSetupLink))
        : control('New setup link', 'setup-link', '', newSetupLink));
      if (member.authenticator) {
        buttons.push(control('Reset authenticator', 'reset', 'sc-btn--quiet', () => confirmStep(td, member, 'reset', 'Reset authenticator',
          'Their authenticator and passkeys stop working.', draw, (m) => act(m, 'admin_reset_authenticator', 'reset'))));
      }
      if (member.disabled) buttons.push(control('Enable account', 'switch', 'sc-btn--quiet', (m) => act(m, 'admin_enable', 'switch')));
      else buttons.push(control('Disable account', 'switch', 'sc-btn--quiet sc-btn--danger', (m) => act(m, 'admin_disable', 'switch')));
    }
    td.replaceChildren(actions(...buttons));
  };
  draw();
  const tr = el('tr', {},
    cell('sc-table__fit', member.displayName),
    cell('', ...email(member.email)),
    cell('sc-table__fit', member.roles.join(', ')),
    cell('', member.status),
    td);
  tr.dataset.member = member.id;
  return tr;
}

// The second step of an action that locks the person out until they act, in the row's place for its actions: the
// action's button again, now the danger one, "Cancel", and what stops working under them. Cancelled ("Cancel", or Escape
// within the step, the safe choice, as a dialog's), the row's actions come back, the focus on the button that asked.
function confirmStep(td, member, action, words, consequence, draw, run) {
  const id = `staff-${action}-${member.id}`;
  const go = el('button', { type: 'button', className: 'sc-btn sc-btn--compact sc-btn--danger', textContent: words });
  go.dataset.action = `${action}-confirm`;
  go.setAttribute('aria-label', `${words}: ${member.displayName}`);
  go.setAttribute('aria-describedby', id);
  // Not done (refused, or no server), the row's actions come back; done, the list is drawn again.
  go.addEventListener('click', () => busy(go, async () => {
    await run(member);
    if (go.isConnected) draw();
  }));
  const back = () => {
    draw();
    td.querySelector(`[data-action="${action}"]`)?.focus();
  };
  const cancel = link('Cancel', back);
  cancel.setAttribute('aria-label', `Cancel: ${words}, ${member.displayName}`);
  const step = actions(go, cancel);
  step.addEventListener('keydown', (event) => {
    if (event.key !== 'Escape' || go.disabled) return;
    event.preventDefault();
    back();
  });
  td.replaceChildren(step, el('p', { className: 'sc-muted', id, textContent: consequence }));
  go.focus();
}

// What became of an action on an account: the page's message or a setup link, which takes the focus, and the list
// again; a refusal in the server's words; one not confirmed as a warning, and the list again, to see whether it was done.
async function answered(member, action, reply, shown) {
  if (reply.value) {
    notices.replaceChildren(shown(reply.value));
    await loadList();
    focusAnswer(notices);
    return;
  }
  const why = asAnswer(failureNotice(reply.failed, 'Not saved.', () => loadList()));
  if (!why) return;
  if (reply.failed.kind === 'unknown') await loadList({ id: member.id, action });
  answer(why);
}

async function act(member, command, action) {
  return answered(member, action, await ask(command, { id: member.id }), (value) => doneNotice(value.message));
}

async function newSetupLink(member) {
  // The account's old password, if it had one, stops working; the link is the only way back in.
  return answered(member, 'setup-link', await ask('admin_setup_link', { id: member.id }),
    (value) => setupLinkNotice('Setup link created.', member.displayName, value));
}

// The form's rules, the page's (InviteForm), checked before asking, by field: the server holds them too.
function check({ email: address, displayName, clinician, admin }) {
  const fields = {};
  if (!address.value.trim()) fields.email = ['Email is required.'];
  else if (address.validity.typeMismatch) fields.email = ['Email must be in the format name@example.com.'];
  if (!displayName.value.trim()) fields.displayName = ['Display name is required.'];
  else if (displayName.value.length > 200) fields.displayName = ['Display name must be 200 characters or fewer.'];
  if (!clinician.checked && !admin.checked) fields.roles = ['Select at least one role.'];
  return fields;
}

// A form that comes back with mistakes: each beside its field, the notice above, and the cursor in the first field to
// fix (the roles' first box for the roles).
function refuse(fields) {
  const rest = showFields(form, fields);
  formSays(notice('Not saved.', rest || 'Fix the highlighted fields and try again.', 'danger'));
  const { email: address, clinician } = form.elements;
  (form.querySelector('[aria-invalid="true"]') ?? (fields.roles ? clinician : address)).focus();
}

form.addEventListener('submit', async (event) => {
  event.preventDefault();
  const { email: address, displayName, clinician, admin } = form.elements;
  const mistakes = check(form.elements);
  if (Object.keys(mistakes).length) {
    refuse(mistakes);
    return;
  }
  const submit = form.querySelector('button');
  const reply = await busy(submit, () => ask('admin_create_staff', {
    email: address.value, displayName: displayName.value, clinician: clinician.checked, admin: admin.checked,
  }));
  const fields = reply.failed?.kind === 'refused' ? reply.failed.fields ?? {} : {};
  showFields(form);
  formSays();
  if (reply.value) {
    const name = displayName.value.trim();
    form.reset();
    notices.replaceChildren(setupLinkNotice('Account created.', name, reply.value));
    await loadList();
    focusAnswer(notices);
    return;
  }
  if (Object.keys(fields).length) {
    refuse(fields);
    return;
  }
  // Not sent, refused for a reason of its own, or not confirmed (the list again, to see whether it was created): said at
  // the form's top, what was typed kept to send again.
  const why = asAnswer(failureNotice(reply.failed, 'Not saved.'));
  if (!why) return;
  if (reply.failed.kind === 'unknown') await loadList();
  formSays(why);
  focusAnswer(formNotice);
});

// An account's desktop sign-ins: how many haven't ended, what revoking loses, and revoking them all.
function openSignIns(member) {
  return staffScreens.open('desktop-sign-ins', (screen) => drawSignIns(screen, member.id, member.displayName));
}

async function drawSignIns(screen, id, name, before = []) {
  const heading = title(1, `Desktop sign-ins: ${name}`);
  const head = [staffScreens.backLink('Back to staff'), heading];
  const { value: summary, failed } = await ask('admin_desktop_sign_ins', { id });
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', async () => {
      await drawSignIns(screen, id, name);
      screen.querySelector('h1').focus();
    });
    if (shown) screen.replaceChildren(...head, ...before, shown);
    return;
  }
  heading.textContent = `Desktop sign-ins: ${summary.displayName}`;
  const body = el('div', { className: 'sc-desktop' });
  if (summary.unended === 0) {
    body.append(notice('No desktop sign-ins.', '', 'info'));
  } else {
    const who = summary.displayName;
    body.append(
      el('p', { textContent: `${who} has ${summary.unended} active desktop ${summary.unended === 1 ? 'sign-in' : 'sign-ins'}.` }),
      el('section', { className: 'sc-notice sc-notice--warning' },
        el('p', {}, el('strong', { textContent: `Revoke ${who}'s desktop sign-ins?` }), ` ${summary.whatIsLost}`),
        el('p', { textContent: summary.revokeNow })),
      el('details', { className: 'sc-prose' }, el('summary', { textContent: 'More about revoking' }), el('ul', {},
        el('li', { textContent: 'Only revoking deletes the data on a computer. Disabling the account or resetting its password or authenticator deletes nothing.' }),
        el('li', { textContent: 'A computer that never connects again locks its SwiftChart data, and closes it 30 days after its last sign-in.' }),
        el('li', { textContent: 'They can sign in again afterwards, unless the account is disabled.' }))),
    );
    if (summary.notNow) {
      body.append(el('p', { className: 'sc-muted', textContent: summary.notNow }));
    } else {
      const revoke = el('button', { type: 'button', className: 'sc-btn sc-btn--danger', textContent: 'Revoke and delete' });
      revoke.addEventListener('click', () => busy(revoke, () => revokeAll(screen, summary)));
      body.append(actions(revoke, link('Cancel', () => staffScreens.back())));
    }
  }
  screen.replaceChildren(...head, ...before, body);
}

// Revoked, back to the list with the page's message, which takes the focus, as the page goes back to the staff page.
// Not confirmed, the count again, to see whether it was done.
async function revokeAll(screen, summary) {
  const { value: revoked, failed } = await ask('admin_revoke', { id: summary.id });
  if (revoked) {
    notices.replaceChildren(doneNotice(revoked.message));
    staffScreens.back();
    focusAnswer(notices);
    return;
  }
  const why = asAnswer(failureNotice(failed, 'Not saved.'));
  if (!why) return;
  await drawSignIns(screen, summary.id, summary.displayName, [why]);
  if (!focusAnswer(screen)) screen.querySelector('h1').focus();
}

export const staffView = {
  id: 'staff',
  for: 'admin',
  open() {
    staffScreens.main();
    notices.replaceChildren();
    formSays();
    showFields(form);
    form.reset();
    form.hidden = true;
    list.replaceChildren();
    loadList();
  },
  close() {
    loads += 1;
    staffScreens.main();
    formSays();
    for (const part of [notices, list, section.querySelector('[data-screen="desktop-sign-ins"]')]) part.replaceChildren();
    form.reset();
  },
};
