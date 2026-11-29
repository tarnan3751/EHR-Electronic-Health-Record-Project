// The Audit view, an administrator's, as the web's audit log (Areas/Clinical/Pages/Admin/Audit.cshtml): the events,
// newest first, with the page's filters and "Older events"; patients by ID, never a value of patient data; times in
// UTC, labeled "UTC". An emergency access's row leads to its review, a screen of this view (access.js). Asked of the
// server each time (common.js).

import { byId, cell, dash, el, empty, failureNotice, link, loading, notice, showFields, table, tag } from '../dom.js';
import { screens } from '../screens.js';
import { utcTime } from '../time.js';
import { openReview, partName } from './access.js';
import { ask } from './common.js';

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

// The filters that can be wrong say so beside themselves (showFields), WebKitGTK showing no message of its own: a
// place for each one's message, tied to its control.
filters.noValidate = true;
const filterNotice = el('div', { className: 'desktop-notices', hidden: true });
filters.before(filterNotice);
// Shows `shown` above the filters, or nothing (and no gap) without it.
function filtersSay(shown) {
  filterNotice.replaceChildren(...(shown ? [shown] : []));
  filterNotice.hidden = !shown;
}
for (const name of ['patient', 'to']) {
  const control = filters.elements[name];
  const error = el('p', { className: 'sc-field__error', id: `${control.id}-error` });
  error.dataset.for = name;
  control.after(error);
  control.setAttribute('aria-describedby', error.id);
}

// An empty date field is marked (data-empty), so that the stylesheet can keep it from reading as a date chosen: some
// systems draw today's date in an empty one.
const dates = [filters.elements.from, filters.elements.to];
function markEmptyDates() {
  for (const date of dates) date.toggleAttribute('data-empty', !date.value);
}
for (const date of dates) for (const type of ['input', 'change']) date.addEventListener(type, markEmptyDates);
filters.addEventListener('reset', () => setTimeout(markEmptyDates));

// A patient's ID as the server reads one (a GUID, with or without its hyphens or braces).
const patientId = /^[{(]?[0-9a-f]{8}(-?)[0-9a-f]{4}\1[0-9a-f]{4}\1[0-9a-f]{4}\1[0-9a-f]{12}[)}]?$/i;

// What's wrong with the filters, by field, before asking: an ID that can't be a patient's, or dates the wrong way round.
function check({ patient, from, to }) {
  const fields = {};
  const id = patient.value.trim();
  if (id && !patientId.test(id)) fields.patient = ["Patient ID must be a patient's ID."];
  if (from.value && to.value && to.value < from.value) fields.to = ['To must be on or after From.'];
  return fields;
}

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
  fill(filters.elements.part, answer.parts.map((part) => [part, partName(part)]));
  fill(filters.elements.actor, answer.staff.map(({ value, name }) => [value, name]));
}

async function load(paged) {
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
  if (!page.events.length) parts.push(empty('No events match.'));
  else {
    parts.push(table('sc-audit', [['When (UTC)'], ['User'], ['Action'], ['Patient'], ['Record'], ['Part'], ['Details']], page.events.map(row)));
  }
  // The page goes older, as the web's does; here, with no browser's Back, newer too.
  const paging = [];
  if (pages.length) {
    paging.push(link('Newer events', () => {
      pages.pop();
      load(true);
    }));
  }
  if (page.more) {
    paging.push(link('Older events', () => {
      pages.push(page.olderBefore);
      load(true);
    }));
  }
  if (paging.length) parts.push(el('p', { className: 'desktop-paging' }, ...paging));
  log.replaceChildren(...parts);
  // Paged, the new page is read from its top, as a page the web opens is: the view at the top and the focus on the
  // title.
  if (paged) {
    const heading = section.querySelector('[data-screen="main"] h1');
    heading.focus({ preventScroll: true });
    window.scrollTo(0, 0);
  }
}

// An event as the page's row shows it: the rows that need review tinted and tagged, so the color is never the only
// sign; an empty cell a muted dash.
function row(event) {
  const access = event.access;
  const tr = el('tr', {},
    cell('sc-table__mono', utcTime(event.occurredAt)),
    cell('', event.actor),
    cell('', event.actionName, ...accessTags(access)),
    event.patientId ? cell('sc-table__id', event.patientId) : dash(),
    event.table ? cell('sc-table__id', `${event.table} ${event.rowId ?? ''}`.trim()) : dash(),
    event.part ? cell('', partName(event.part)) : dash(),
    details(event));
  if (access && !access.outcome) tr.className = 'sc-table__flagged';
  return tr;
}

// An emergency access: "Needs review" until reviewed, then "Reviewed" and, when so, "Not appropriate"; either way the
// way to its review.
function accessTags(access) {
  if (!access) return [];
  const tags = access.outcome
    ? [tag('Reviewed'), ...(access.outcome === 'not-appropriate' ? [tag('Not appropriate', 'danger')] : [])]
    : [tag('Needs review', 'danger')];
  const open = link('Open the review', () => openReview(auditScreens, access.id, 'Back to audit log'));
  open.dataset.reviewLink = '';
  return [...tags.flatMap((each) => [' ', each]), ' ', open];
}

function details(event) {
  const td = el('td', {});
  if (event.reason) td.append(event.reason, ' ');
  if (event.sensitive) {
    // A write to a sensitive item: that it changed and who changed it, never its values.
    td.append(tag('Sensitive', 'warning'), ' ', el('span', { textContent: 'A sensitive item changed. Its values aren\'t shown here.' }));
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

// "Show": the filters checked first, each mistake beside its field and the cursor in the first; then the log as they
// ask, from its newest event.
filters.addEventListener('submit', (event) => {
  event.preventDefault();
  const mistakes = check(filters.elements);
  showFields(filters, mistakes);
  if (Object.keys(mistakes).length) {
    filtersSay(notice('Not shown.', 'Fix the highlighted fields and try again.', 'danger'));
    filters.querySelector('[aria-invalid="true"]')?.focus();
    return;
  }
  filtersSay();
  apply();
  load();
});

export const auditView = {
  id: 'audit',
  for: 'admin',
  open() {
    auditScreens.main();
    filters.reset();
    showFields(filters);
    filtersSay();
    markEmptyDates();
    apply();
    log.replaceChildren();
    load();
  },
  close() {
    loads += 1;
    auditScreens.main();
    pages = [];
    filters.reset();
    showFields(filters);
    filtersSay();
    log.replaceChildren();
    section.querySelector('[data-screen="review"]').replaceChildren();
  },
};
