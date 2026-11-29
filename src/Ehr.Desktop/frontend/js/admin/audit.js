// The Audit view, an administrator's, as the web's audit log (Areas/Clinical/Pages/Admin/Audit.cshtml): the events,
// newest first, with the page's filters and "Older events"; patients by ID, never a value of patient data. An emergency
// access's row leads to its review, a screen of this view (access.js). Asked of the server each time (common.js).

import { byId, el } from '../dom.js';
import { screens } from '../screens.js';
import { openReview } from './access.js';
import { ask, cell, dash, failureNotice, link, loading, table, utc } from './common.js';

const section = byId('audit');
const filters = byId('audit-filters');
const log = byId('audit-log');
// Back from a review, the same page of the log, its review tags as they are now.
const auditScreens = screens(section, () => load());
// The pages older than the first, by where each starts (before), for "Newer events" to go back up.
let pages = [];
let loads = 0;

// The filters as the form had them when "Show" was chosen, by the API's names; paging keeps them.
let applied = {};

function apply() {
  const { action, part, actor, patient, from, to, flagged, review } = filters.elements;
  applied = {
    action: action.value, part: part.value, actor: actor.value, patient: patient.value, from: from.value, to: to.value,
    flagged: flagged.checked, review: review.value,
  };
  pages = [];
}

// The filters' choices, from the server, as the page lists them, each after "Any" (or "Anyone"), keeping what's chosen.
function showChoices(answer) {
  const fill = (select, choices) => {
    const chosen = select.value;
    select.replaceChildren(select.options[0], ...choices.map(([value, name]) => el('option', { value, textContent: name })));
    select.value = chosen;
  };
  fill(filters.elements.action, answer.actions.map(({ value, name }) => [value, name]));
  fill(filters.elements.part, answer.parts.map((part) => [part, part]));
  fill(filters.elements.actor, answer.staff.map(({ value, name }) => [value, name]));
}

async function load(focus) {
  const run = ++loads;
  if (!log.firstChild) log.replaceChildren(loading());
  const { value: page, failed } = await ask('admin_audit', { query: { ...applied, before: pages.at(-1) ?? null } });
  if (run !== loads) return;
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', () => load());
    if (shown) log.replaceChildren(shown);
    return;
  }
  showChoices(page);
  const parts = [];
  if (!page.events.length) parts.push(el('p', { className: 'sc-empty', textContent: 'No events match.' }));
  else {
    parts.push(table('sc-audit', [['When (UTC)'], ['User'], ['Action'], ['Patient'], ['Record'], ['Part'], ['Details']], page.events.map(row)));
  }
  // The page goes older, as the web's does; here, with no browser's Back, newer too.
  const paging = [];
  if (pages.length) {
    paging.push(link('Newer events', () => {
      pages.pop();
      load('newer');
    }));
  }
  if (page.more) {
    paging.push(link('Older events', () => {
      pages.push(page.olderBefore);
      load('older');
    }));
  }
  if (paging.length) parts.push(el('p', { className: 'desktop-paging' }, ...paging));
  log.replaceChildren(...parts);
  // Paged, the focus stays on the way it went, or on the title where that way is gone.
  if (focus) {
    const ways = log.querySelectorAll('.desktop-paging a');
    const way = [...ways].find((a) => a.textContent.startsWith(focus === 'older' ? 'Older' : 'Newer'));
    (way ?? section.querySelector('h1')).focus();
  }
}

// An event as the page's row shows it: the rows that need review tinted and tagged, so the color is never the only
// sign; an empty cell a muted dash.
function row(event) {
  const access = event.access;
  const tr = el('tr', {},
    cell('sc-table__mono', utc(event.occurredAt)),
    cell('', event.actor),
    cell('', event.actionName, ...accessTags(access)),
    event.patientId ? cell('sc-table__id', event.patientId) : dash(),
    event.table ? cell('sc-table__id', `${event.table} ${event.rowId ?? ''}`.trim()) : dash(),
    event.part ? cell('sc-table__mono', event.part) : dash(),
    details(event));
  if (access && !access.outcome) tr.className = 'sc-table__flagged';
  return tr;
}

// An emergency access: "Review" until reviewed, then "Reviewed" and, when so, "Not appropriate"; either way the way to
// its review.
function accessTags(access) {
  if (!access) return [];
  const tag = (words, tone = '') => [' ', el('span', { className: `sc-tag ${tone}`.trim(), textContent: words })];
  const tags = access.outcome
    ? [...tag('Reviewed'), ...(access.outcome === 'not-appropriate' ? tag('Not appropriate', 'sc-tag--danger') : [])]
    : tag('Review', 'sc-tag--danger');
  const open = link('Open the review', () => openReview(auditScreens, access.id, 'Back to audit log'));
  open.dataset.reviewLink = '';
  return [...tags, ' ', open];
}

function details(event) {
  const td = el('td', {});
  if (event.reason) td.append(event.reason, ' ');
  if (event.sensitive) {
    // A write to a sensitive item: that it changed and who changed it, never its values.
    td.append(el('span', { className: 'sc-tag sc-tag--warning', textContent: 'Sensitive' }), ' ',
      el('span', { textContent: 'A sensitive item changed. Its values aren\'t shown here.' }));
  } else if (event.table === 'chart_history') {
    td.append(el('span', { className: 'sc-muted', textContent: 'A copy for the lists\' history. Its values aren\'t shown here: see the entry\'s own event.' }));
  } else if (event.fields) {
    // A write to patient data: the names of the fields it changed, never a value.
    const fields = el('span', { className: 'sc-table__id', textContent: event.fields });
    fields.dataset.auditFields = '';
    td.append(el('span', { className: 'sc-muted', textContent: 'Fields changed:' }), ' ', fields);
  } else if (!event.reason && !event.details) {
    td.append(el('span', { className: 'sc-table__muted', textContent: '—' }));
  }
  if (event.details) td.append(el('details', {}, el('summary', { textContent: 'Details' }), el('pre', { textContent: event.details })));
  return td;
}

filters.addEventListener('submit', (event) => {
  event.preventDefault();
  apply();
  load();
});

export const auditView = {
  id: 'audit',
  for: 'admin',
  open() {
    auditScreens.main();
    filters.reset();
    apply();
    log.replaceChildren();
    load();
  },
  close() {
    loads += 1;
    auditScreens.main();
    pages = [];
    filters.reset();
    log.replaceChildren();
    section.querySelector('[data-screen="review"]').replaceChildren();
  },
};
