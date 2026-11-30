// The Inbox view, the app bar's one Inbox, as the web's inbox shows it (Areas/Clinical/Pages/Inbox/Index.cshtml): a
// clinician's items, an administrator's (admin/inbox.js), and for an account with both roles both lists, under one
// heading each, with the same tabs, Needs action and Done. Asked of the server each time it's shown
// (src-tauri/src/inbox.rs): nothing of the inbox is kept on this computer.
//
// A clinician's item names its patient, as the page does, and opens where the page's link goes: the screen of the
// patient's chart for it (a conversation, messages.js; results and a refill request, orders/; a note and a pre-visit
// form's answers, their areas'), over the chart in the Patients view, with the way back to the inbox beside the chart's
// ("Back to chart", "Back to inbox"). The app bar still has Inbox as the current view meanwhile (showView, state.js).
//
// "Mark done" is offered where the page offers it, and is sent once. Its answer is one notice, which takes the focus:
// refused ("Nothing to mark."), not confirmed (the list asked for again, to show whether it was done), or not sent
// ("Not saved. Offline.", with "Try again", the list left as it was); gone once a later try is answered. Done, the list
// is drawn again with the focus on the next "Mark done".

import { asAnswer, busy, button, byId, cell, dash, el, empty, failureNotice, focusAnswer, link, loading, muted, notice, stated, table } from '../dom.js';
import { clinicTime } from '../time.js';
import { ask } from '../admin/common.js';
import { inboxView as administratorsInbox } from '../admin/inbox.js';
import { openChartAction } from '../patients/actions.js';
import { showChart } from '../patients/parts.js';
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

// Back to the inbox from a screen an item opened: the Inbox view chosen in the app bar (again, while it is the view
// shown), which draws the list as it is now, an answered item done.
const backToInbox = () => byId('views').querySelector('a[data-view="inbox"]').click();

// The patient's chart, in the Patients view's place, and on it `then`, a screen of the chart's: as the inbox's links go
// to the patient's pages on the web. The app bar keeps Inbox as the current view meanwhile (showView's `current`,
// state.js), until the person chooses a view there. Nothing opens if the view on screen keeps the person.
async function openPatient(item, then = null) {
  if (!(await showView('patients-view', { current: 'inbox' }))) return;
  // The chart's head offers "Back to inbox" first, as long as the chart is up, the inbox screen's "Back to chart" included.
  showChart({ id: item.patientId, name: item.patientName ?? '', mrn: item.patientMrn ?? '', born: '', onPanel: true },
    { back: { words: 'Back to inbox', go: backToInbox } });
  if (then) openChartAction(then.id, then.params);
}

// The chart's screen each kind opens, with what it takes: a conversation (messages.js), a refill request (the orders'
// "refill-request"), an order's results (the orders' "orders"), a note (the notes' "notes") and a pre-visit form's
// answers ("forms"). Each is given `inbox`, the way back here, to offer beside "Back to chart". Where the screen's area
// isn't in this build, openChartAction finds no action and the chart stays.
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
  const what = cell('', el('span', { className: 'sc-tag', textContent: item.kindName }), ` ${item.summary}`);
  // A value outside its reference range, and a pre-visit form's answer to review: these come first.
  if (item.abnormal) what.append(' ', el('span', { className: 'sc-tag sc-tag--warning', textContent: 'Abnormal' }));
  if (item.needsReview) what.append(' ', el('span', { className: 'sc-tag sc-tag--danger', textContent: 'Needs review' }));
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
  return tr;
}

// "Mark done": answered, the list again, so it shows what the server has now; not sent, the list as it was, with the one
// notice that says so and "Try again", which sends it again.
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
    clear();
    if (roles.clinician) load();
  });
}

function clear() {
  loads += 1;
  notices.replaceChildren();
  list.replaceChildren();
}

// The account's roles as the app bar offers its views (views.js), which it has done by the time a view opens, before
// the views' render: a clinician's Patients, an administrator's Inbox.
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
  // Signed out: nothing of either list stays, nor whose they were.
  close() {
    clear();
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
