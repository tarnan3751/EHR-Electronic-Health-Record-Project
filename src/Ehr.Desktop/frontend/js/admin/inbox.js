// The Inbox view, an administrator's, as the web's inbox shows one (Areas/Clinical/Pages/Inbox/Index.cshtml): their
// items alone, whatever other roles the account holds, needing action or done; patients by ID. An emergency access to
// review leads to its review, a screen of this view (access.js), and reviewing it is what marks it done; results no
// clinician could receive say what to ask a clinician. Asked of the server each time it's shown (common.js).

import { byId, el } from '../dom.js';
import { screens } from '../screens.js';
import { openReview } from './access.js';
import { ask, cell, clinicTime, dash, failureNotice, link, loading, table } from './common.js';

const section = byId('inbox');
const list = byId('inbox-list');
const tabs = [...byId('inbox-tabs').querySelectorAll('a')];
// Back from a review, the list as it is now: a reviewed access is done.
const inboxScreens = screens(section, () => load());
let done = false;
let loads = 0;
// Shown to an administrator: the tabs ask for this list only then, never for a clinician's sign-in, whose Inbox shares
// them (inbox/view.js).
let active = false;

function showTabs() {
  for (const tab of tabs) {
    if ((tab.dataset.done === 'true') === done) tab.setAttribute('aria-current', 'page');
    else tab.removeAttribute('aria-current');
  }
}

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
  if (!inbox.items.length) {
    list.replaceChildren(el('p', { className: 'sc-empty', textContent: done ? 'Nothing done yet.' : 'Nothing needs your action.' }));
    return;
  }
  // Each row: when, one line saying what it is, the patient, then what to do about it, on the right.
  const parts = [table('', [[done ? 'Done' : 'Received', 'sc-table__fit'], ['What'], ['Patient', 'sc-table__fit'], ['', 'sc-table__actions']], inbox.items.map(row))];
  if (inbox.more) parts.push(el('p', { className: 'sc-muted', textContent: `Showing the first ${inbox.limit}.` }));
  list.replaceChildren(...parts);
}

function row(item) {
  const what = cell('', el('span', { className: 'sc-tag', textContent: item.kindName }), ` ${item.summary}`);
  const todo = el('div', { className: 'sc-actions' });
  if (item.emergencyAccessId) {
    const review = link('Review the access', () => openReview(inboxScreens, item.emergencyAccessId, 'Back to inbox'));
    review.dataset.inboxSource = '';
    todo.append(review);
  }
  const actions = cell('sc-table__actions', todo);
  // What an administrator can do about results no clinician could receive.
  if (item.note) actions.append(el('p', { className: 'sc-muted', textContent: item.note }));
  const tr = el('tr', {}, cell('sc-table__mono', clinicTime(item.doneAt ?? item.createdAt)), what,
    item.patientId ? cell('sc-table__id', item.patientId) : dash(), actions);
  tr.dataset.inboxItem = item.kind;
  return tr;
}

for (const tab of tabs) {
  tab.addEventListener('click', (event) => {
    event.preventDefault();
    if (!active) return;
    done = tab.dataset.done === 'true';
    showTabs();
    list.replaceChildren();
    load();
  });
}

export const inboxView = {
  id: 'inbox',
  for: 'admin',
  open() {
    active = true;
    inboxScreens.main();
    done = false;
    showTabs();
    list.replaceChildren();
    load();
  },
  close() {
    active = false;
    loads += 1;
    inboxScreens.main();
    list.replaceChildren();
    section.querySelector('[data-screen="review"]').replaceChildren();
  },
};
