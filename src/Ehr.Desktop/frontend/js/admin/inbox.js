// An administrator's half of the Inbox view, as the web's inbox (Areas/Clinical/Pages/Inbox/Index.cshtml): their items
// alone, patients by ID. An emergency access leads to its review (access.js), which marks it done. Asked of the server
// each time it's shown.

import { byId, cell, dash, el, empty, failureNotice, link, loading, muted, table, tag } from '../dom.js';
import { screens } from '../screens.js';
import { clinicTime, clinicZone } from '../time.js';
import { openReview } from './access.js';
import { countInbox } from '../inbox/count.js';
import { ask } from '../tauri.js';

const section = byId('inbox');
const list = byId('inbox-list');
// Back from a review, the list as it is now: a reviewed access is done.
const inboxScreens = screens(section, () => load());
let done = false;
let loads = 0;

async function load() {
  const run = ++loads;
  if (!list.firstChild) list.replaceChildren(loading());
  const { value: inbox, failed } = await ask('admin_inbox', { done });
  if (run !== loads) return;
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', () => load());
    if (shown) list.replaceChildren(shown);
    return;
  }
  countInbox({ listRead: true });
  if (!inbox.items.length) {
    list.replaceChildren(empty(done ? 'Nothing done yet.' : 'Nothing needs your action.'));
    return;
  }
  // Each row: when, on the clinic's clock as the answer names it (or as the latest answer did, else UTC, labeled), one
  // line saying what it is, the patient, then what to do about it, on the right.
  const zone = inbox.clinicTimeZone ?? clinicZone();
  const parts = [table('', [[done ? 'Done' : 'Received', 'sc-table__fit'], ['What'], ['Patient', 'sc-table__fit'], ['', 'sc-table__actions']],
    inbox.items.map((item) => row(item, zone)))];
  if (inbox.more) parts.push(muted(`Showing the first ${inbox.limit}.`));
  list.replaceChildren(...parts);
}

function row(item, zone) {
  const what = cell('', tag(item.kindName), ` ${item.summary}`);
  const todo = el('div', { className: 'sc-actions' });
  if (item.emergencyAccessId) {
    const review = link('Review the access', () => openReview(inboxScreens, item.emergencyAccessId, 'Back to inbox'));
    review.dataset.inboxSource = '';
    todo.append(review);
  }
  const actions = cell('sc-table__actions', todo);
  // What an administrator can do about results no clinician could receive.
  if (item.note) actions.append(muted(item.note));
  const tr = el('tr', {}, cell('sc-table__mono', clinicTime(item.doneAt ?? item.createdAt, zone)), what,
    item.patientId ? cell('sc-table__id', item.patientId) : dash(), actions);
  tr.dataset.inboxItem = item.kind;
  tr.dataset.inboxId = item.id;
  return tr;
}

// The administrator's half of the Inbox view (inbox/view.js), which owns the tabs.
export const administratorsInbox = {
  open() {
    inboxScreens.main();
    done = false;
    list.replaceChildren();
    load();
  },
  // The list as it is now, in place: the app bar's count changed (inbox/view.js).
  refresh: () => load(),
  // A tab chosen: Needs action, or Done.
  showDone(value) {
    done = value;
    list.replaceChildren();
    load();
  },
  close() {
    loads += 1;
    inboxScreens.main();
    list.replaceChildren();
    section.querySelector('[data-screen="review"]').replaceChildren();
  },
};
