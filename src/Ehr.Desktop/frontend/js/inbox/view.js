// The Inbox view, as the web's inbox (Areas/Clinical/Pages/Inbox/Index.cshtml): a clinician's items and an
// administrator's (admin/inbox.js), both under one heading each for an account with both roles. This module owns the
// tabs. Asked of the server each time it's shown (inbox.rs); nothing of the inbox is kept on this computer.
//
// A clinician's item opens the chart's screen for it over the chart in the Patients view, with "Back to inbox" beside
// "Back to chart"; the app bar keeps Inbox current meanwhile (showView).
//
// "Mark done" is sent once. Its answer is one notice, focused; done, the list is drawn again with the focus on the next
// "Mark done".

import { asAnswer, busy, button, byId, cell, dash, el, empty, failureNotice, focusAnswer, link, loading, muted, notice, stated, table, tag } from '../dom.js';
import { clinicTime } from '../time.js';
import { ask } from '../tauri.js';
import { administratorsInbox } from '../admin/inbox.js';
import { openChartAction } from '../patients/actions.js';
import { showChart } from '../patients/parts.js';
import { clearInboxCount, countInbox, COUNT_CHANGED } from './count.js';
import { showView } from '../state.js';
// The chart's Messages action, registered as it loads (patients/actions.js), which a conversation opens.
import './messages.js';

const section = byId('inbox');
const tabs = [...byId('inbox-tabs').querySelectorAll('a')];
const administrators = byId('inbox-list');
// The clinician's list, before the administrator's, each under its heading when the account has both roles.
const mineHeading = el('h2', { textContent: 'Clinician', hidden: true });
const theirsHeading = el('h2', { textContent: 'Administrator', hidden: true });
const notices = el('div');
const list = el('div');
const mine = el('div', {}, mineHeading, notices, list);
mine.id = 'inbox-clinician';
administrators.before(mine, theirsHeading);

let roles = { clinician: false, admin: false };
let done = false;
let loads = 0;

function showTabs() {
  for (const tab of tabs) {
    if ((tab.dataset.done === 'true') === done) tab.setAttribute('aria-current', 'page');
    else tab.removeAttribute('aria-current');
  }
}

function showRoles() {
  const both = roles.clinician && roles.admin;
  mine.hidden = !roles.clinician;
  administrators.hidden = !roles.admin;
  mineHeading.hidden = !both;
  theirsHeading.hidden = !both;
}

// Which item's "Mark done" had the focus, so it goes to the row now in its place once the list is drawn again.
async function load(focusAt = null) {
  const run = ++loads;
  if (!list.firstChild) list.replaceChildren(loading());
  const { value: inbox, failed } = await ask('inbox_items', { done });
  if (run !== loads) return;
  if (failed) {
    // "Try again" goes with the list drawn again: the focus, lost with it, goes to the view's title.
    const shown = failureNotice(failed, 'Not shown.', async () => {
      await load();
      if (!document.activeElement || document.activeElement === document.body) section.querySelector('h1')?.focus();
    });
    if (shown) list.replaceChildren(shown);
    return;
  }
  // The list as it is now, and the app bar's count with it ("Mark done" draws it again too).
  countInbox({ listRead: true });
  const parts = [];
  if (inbox.notNow) parts.push(muted(inbox.notNow));
  if (!inbox.items.length) {
    parts.push(empty(done ? 'Nothing done yet.' : 'Nothing needs your action.'));
  } else {
    // Each row: when, one line saying what it is, the patient, then what to do about it, on the right.
    parts.push(table('', [[done ? 'Done' : 'Received', 'sc-table__fit'], ['What'], ['Patient', 'sc-table__fit'], ['', 'sc-table__actions']],
      inbox.items.map((item) => row(item, inbox.clinicTimeZone))));
    if (inbox.more) parts.push(muted(`Showing the first ${inbox.limit}.`));
  }
  list.replaceChildren(...parts);
  if (focusAt !== null) {
    const buttons = [...list.querySelectorAll('button[data-mark-done]')];
    (buttons[Math.min(focusAt, buttons.length - 1)] ?? section.querySelector('h1')).focus();
  }
}

// Back to the inbox: the Inbox view chosen in the app bar, which draws the list as it is now.
const backToInbox = () => byId('views').querySelector('a[data-view="inbox"]').click();

// The patient's chart in the Patients view, and on it `then`, a screen of the chart's. Nothing opens if the view on
// screen keeps the person (an unsaved note).
async function openPatient(item, then = null) {
  if (!(await showView('patients-view', { current: 'inbox' }))) return;
  // The chart's head offers "Back to inbox" first, as long as the chart is up, the inbox screen's "Back to chart" included.
  showChart({ id: item.patientId, name: item.patientName ?? '', mrn: item.patientMrn ?? '', born: '', onPanel: true },
    { back: { words: 'Back to inbox', go: backToInbox } });
  if (then) openChartAction(then.id, then.params);
}

// The chart action each kind opens, with `inbox`, the way back here. An action not in this build leaves the chart.
const screens = {
  conversation: (source) => ({ id: 'messages', params: { thread: source, inbox: backToInbox } }),
  refill: (source) => ({ id: 'refill-request', params: { request: source, inbox: backToInbox } }),
  results: (source) => ({ id: 'orders', params: { results: source, inbox: backToInbox } }),
  note: (source) => ({ id: 'notes', params: { note: source, inbox: backToInbox } }),
  'form-answers': (source) => ({ id: 'forms', params: { response: source, inbox: backToInbox } }),
};

function opens(item) {
  const target = item.opens.target;
  const go = () => openPatient(item, screens[target]?.(item.opens.source) ?? null);
  const element = link(item.opens.words, go);
  element.dataset.inboxSource = target;
  return element;
}

function row(item, zone) {
  const what = cell('', tag(item.kindName), ` ${item.summary}`);
  // A value outside its reference range, and a pre-visit form's answer to review: these come first.
  if (item.abnormal) what.append(' ', tag('Abnormal', 'warning'));
  if (item.needsReview) what.append(' ', tag('Needs review', 'danger'));
  const patient = item.patientName
    ? cell('sc-table__fit', link(item.patientName, () => openPatient(item)), ' ', el('span', { className: 'sc-table__mono sc-table__muted', textContent: item.patientMrn ?? '' }))
    : item.patientId ? cell('sc-table__id', item.patientId) : dash();
  const todo = el('div', { className: 'sc-actions' });
  if (item.opens) todo.append(opens(item));
  if (item.markDone) {
    const mark = button('Mark done', () => markDone(item, mark), 'sc-btn sc-btn--compact');
    mark.setAttribute('aria-label', `Mark done: ${item.summary}`);
    mark.dataset.markDone = '';
    todo.append(mark);
  }
  const actions = cell('sc-table__actions', todo);
  if (item.note) actions.append(muted(item.note));
  const tr = el('tr', {}, cell('sc-table__mono', clinicTime(item.doneAt ?? item.createdAt, zone)), what, patient, actions);
  tr.dataset.inboxItem = item.kind;
  tr.dataset.inboxId = item.id;
  return tr;
}

// The count changed and no list here asked: an item arrived, or was answered somewhere else. Each list on screen is
// read again, and the focus stays on the item it was on (or, that item gone, goes to the view's title).
document.addEventListener(COUNT_CHANGED, async () => {
  for (const [shown, within, read] of [[roles.clinician, list, () => load()], [roles.admin, administrators, () => administratorsInbox.refresh()]]) {
    if (!shown || within.offsetParent === null) continue;
    const active = within.contains(document.activeElement) ? document.activeElement : null;
    const id = active?.closest('tr[data-inbox-id]')?.dataset.inboxId;
    const nth = active ? [...active.closest('tr')?.querySelectorAll('a, button') ?? []].indexOf(active) : -1;
    await read();
    if (!active || within.contains(document.activeElement)) continue;
    const row = [...within.querySelectorAll('tr[data-inbox-id]')].find((each) => each.dataset.inboxId === id);
    (row?.querySelectorAll('a, button')[nth] ?? section.querySelector('h1')).focus();
  }
});

// "Mark done": answered, the list again; not sent, the list as it was, with "Try again".
async function markDone(item, control) {
  const at = [...list.querySelectorAll('button[data-mark-done]')].indexOf(control);
  await busy(control, () => send(item, at));
}

async function send(item, at) {
  const { failed } = await ask('inbox_mark_done', { id: item.id });
  if (failed?.kind === 'stopped') return;
  if (!failed) {
    notices.replaceChildren();
    await load(at);
    return;
  }
  // The page's words when refused, said as it says them (the item was done already, or isn't this person's), which may
  // start with their own state; not confirmed, the state and the place to check; not sent, "Not saved. Offline.".
  const said = asAnswer(failed.kind === 'refused' ? stated('Not saved.', failed.words, 'info')
    : failed.kind === 'unknown' ? notice('Not confirmed.', 'Check the list before marking it done again.', 'warning')
      : failureNotice(failed, 'Not saved.', failed.kind === 'unreachable' ? () => send(item, at) : undefined));
  notices.replaceChildren(...(said ? [said] : []));
  if (failed.kind !== 'unreachable') await load(null);
  focusAnswer(notices);
}

for (const tab of tabs) {
  tab.addEventListener('click', (event) => {
    event.preventDefault();
    done = tab.dataset.done === 'true';
    showTabs();
    if (roles.admin) administratorsInbox.showDone(done);
    clear();
    if (roles.clinician) load();
  });
}

function clear() {
  loads += 1;
  notices.replaceChildren();
  list.replaceChildren();
}

// The account's roles, read from the app bar's links (views.js sets them before a view opens).
const offered = (view) => !byId('views').querySelector(`a[data-view="${view}"]`).hidden;

export const inboxView = {
  id: 'inbox',
  // Drawn at once, so that views.js focuses the main screen's heading: an administrator back from a review included.
  open() {
    roles = { clinician: offered('patients-view'), admin: offered('staff') };
    showRoles();
    done = false;
    showTabs();
    clear();
    // Each role's list asks only for its own: neither's command runs for the other.
    if (roles.admin) administratorsInbox.open();
    else administratorsInbox.close();
    if (roles.clinician) load();
  },
  // Signed out: nothing of either list stays, nor whose they were, nor the app bar's count.
  close() {
    clear();
    clearInboxCount();
    administratorsInbox.close();
    roles = { clinician: false, admin: false };
    done = false;
    showRoles();
  },
  render(view, signedIn) {
    roles = { clinician: Boolean(signedIn && view.lock.clinician), admin: Boolean(signedIn && view.lock.admin) };
    showRoles();
  },
};
