// The chart's lists screens, as the web shows them: the allergies, medications and diagnoses with each entry's
// "Change" and each list's "Add" (Chart.cshtml), "Record no known allergies", the entry form with its code search
// (Lists/Entry.cshtml, js/code-search.js), and the lists' history (Lists/History.cshtml). Opened from the chart: "Add …"
// in each list's panel, and the lists themselves from the row under the banner. The server holds every rule and word
// (DesktopChartEditingApi); nothing is kept here.

import { el } from '../dom.js';
import { ask, busy, failureNotice, loading, showFields } from '../admin/common.js';
import { registerChartAction } from '../patients/actions.js';
import { Flow, action, done, focused, heading, when } from './flow.js';

const TITLE = 'Allergies, medications and diagnoses';
const HISTORY = 'History of allergies, medications and diagnoses';

registerChartAction({
  id: 'chart-lists',
  label: TITLE,
  open(patient, screen) {
    const flow = new Flow(patient, screen);
    flow.go((notices) => drawLists(flow, false, notices));
  },
});

for (const [list, label] of [['allergies', 'Add allergy'], ['medications', 'Add medication'], ['diagnoses', 'Add diagnosis']]) {
  registerChartAction({
    id: `add-${list}`,
    label,
    panel: list,
    open(patient, screen) {
      const flow = new Flow(patient, screen);
      flow.go((notices) => drawEntry(flow, list, null, notices));
    },
  });
}

let forms = 0;

// What a failed read draws: its notice, with "Try again" when no server answered.
function notShown(flow, title, back, failed, retry, notices) {
  const shown = failureNotice(failed, 'Not shown.', retry);
  // Stopped: the lock or the sign-in takes over, and nothing is left here.
  if (shown) flow.show(flow.backLink(back), heading(title), ...notices, focused(shown));
  else flow.element.replaceChildren();
}

async function drawLists(flow, sensitive, notices) {
  flow.element.replaceChildren(heading(TITLE), loading());
  const { value: lists, failed } = await ask('chart_lists', { patient: flow.patient.id, sensitive });
  if (!flow.isOpen()) return;
  if (failed) {
    notShown(flow, TITLE, 'Back to chart', failed, () => drawLists(flow, sensitive, notices), notices);
    return;
  }
  const again = (shown) => flow.replace((more) => drawLists(flow, shown, more));
  const add = (list, label) => (lists.canChange
    ? [el('p', { className: 'sc-actions' }, button(label, () => flow.go((more) => drawEntry(flow, list, null, more))))]
    : []);
  const change = (list, entry) => {
    if (!lists.canChange) return [];
    const link = action('Change', () => flow.go((more) => drawEntry(flow, list, entry.id, more)));
    link.setAttribute('aria-label', `Change: ${entry.display}`);
    return [el('span', { className: 'sc-list__actions' }, link)];
  };
  const item = (list, entry, ...main) => el('li', {}, el('span', { className: 'sc-list__main' }, ...main), ...change(list, entry));
  const tag = (text, tone) => [' ', el('span', { className: `sc-tag sc-tag--${tone}`, textContent: text })];
  const muted = (text) => el('p', { className: 'sc-muted', textContent: text });

  const allergies = [];
  if (lists.allergies.length) {
    allergies.push(el('ul', { className: 'sc-list' }, ...lists.allergies.map((allergy) => item('allergies', allergy,
      el('strong', { textContent: allergy.display }), ...(allergy.reaction ? [`: ${allergy.reaction}`] : []),
      ...(allergy.highRisk ? tag('High risk', 'danger') : [])))));
  } else if (lists.allergyStatus === 'none-known') {
    const by = lists.noKnownAllergiesRecordedBy ? ` by ${lists.noKnownAllergiesRecordedBy}` : '';
    allergies.push(el('p', { textContent: `No known allergies (recorded ${day(lists.noKnownAllergiesRecordedAt, lists.clinicTimeZone)}${by}).` }));
  } else {
    allergies.push(muted('No allergy information recorded.'));
    if (lists.canChange) {
      const record = button('Record no known allergies', () => recordNoneKnown(flow, record, sensitive));
      allergies.push(el('p', {}, record));
    }
  }
  const medications = lists.medications.length
    ? [el('ul', { className: 'sc-list' }, ...lists.medications.map((medication) => item('medications', medication,
      el('strong', { textContent: medication.display }), ...(medication.dosage ? [`: ${medication.dosage}`] : []),
      ...(medication.sensitive ? tag('Sensitive', 'warning') : []))))]
    : [muted('No active medications.')];
  const diagnoses = lists.diagnoses.length
    ? [el('ul', { className: 'sc-list' }, ...lists.diagnoses.map((diagnosis) => item('diagnoses', diagnosis,
      el('strong', { textContent: diagnosis.display }), ...(diagnosis.code ? [` (${diagnosis.code})`] : []),
      ...(diagnosis.onsetDate ? [` since ${plainDate(diagnosis.onsetDate)}`] : []),
      ...(diagnosis.sensitive ? tag('Sensitive', 'warning') : []))))]
    : [muted('No active diagnoses.')];

  flow.show(
    flow.backLink('Back to chart'),
    heading(TITLE),
    ...notices,
    ...sensitiveNotice(lists, again, (count) => `${count} ${count === 1 ? 'diagnosis or medication is' : 'diagnoses or medications are'} not shown. `),
    panel('Allergies', ...add('allergies', 'Add allergy'), ...allergies),
    panel('Medications', ...add('medications', 'Add medication'), ...medications),
    panel('Diagnoses', ...add('diagnoses', 'Add diagnosis'), ...diagnoses),
    el('p', { className: 'sc-chart__more' }, action(HISTORY, () => flow.go((more) => drawHistory(flow, lists.sensitiveShown, more)))),
  );
}

function button(label, onClick) {
  const element = el('button', { type: 'button', className: 'sc-btn sc-btn--compact', textContent: label });
  element.addEventListener('click', onClick);
  return element;
}

function panel(title, ...content) {
  const id = `chart-editing-${title.toLowerCase()}-${++forms}`;
  const section = el('section', { className: 'sc-panel' }, el('h3', { className: 'sc-panel__title', id, textContent: title }), ...content);
  section.setAttribute('aria-labelledby', id);
  return section;
}

// Sensitive items shown, with the way to hide them; or hidden and counted, with the way to show them (logged).
function sensitiveNotice(answer, again, hiddenWords) {
  const info = (state, ...rest) => el('p', { className: 'sc-notice sc-notice--info' }, el('span', { className: 'sc-notice__state', textContent: state }), ' ', ...rest);
  if (answer.sensitiveShown) return [info('Sensitive items shown.', 'Your view is logged. ', action('Hide sensitive items', () => again(false)))];
  if (answer.sensitiveHidden > 0) return [info('Sensitive items hidden.', hiddenWords(answer.sensitiveHidden), action('Show sensitive items', () => again(true)))];
  return [];
}

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

// A date as the chart writes it, "Mar 4, 2026", from "2026-03-04".
function plainDate(date) {
  const [year, month, dayOf] = date.split('-').map(Number);
  return `${MONTHS[month - 1]} ${dayOf}, ${year}`;
}

// A moment's day on the clinic's calendar, "Mar 4, 2026".
const day = (moment, zone) => when(moment, zone).split(' ').slice(0, 3).join(' ');

async function recordNoneKnown(flow, control, sensitive) {
  const answer = await busy(control, () => ask('chart_no_known_allergies', { patient: flow.patient.id }));
  if (!flow.isOpen()) return;
  if (answer.value) {
    flow.changed = true;
    await flow.replace((notices) => drawLists(flow, sensitive, notices), [done('Saved.', answer.value.notice)]);
    return;
  }
  const { failed } = answer;
  if (failed.kind === 'stopped') return;
  if (failed.kind === 'unknown') flow.changed = true;
  // The lists as they are now, with what happened.
  await flow.replace((notices) => drawLists(flow, sensitive, notices), [focused(failureNotice(failed, 'Not saved.'))]);
}

// The entry form: a new entry of `list`, or the entry `entryId`.
async function drawEntry(flow, list, entryId, notices) {
  flow.element.replaceChildren(heading('Loading…'), loading());
  const { value: form, failed } = await ask('chart_entry', { patient: flow.patient.id, list, entry: entryId });
  if (!flow.isOpen()) return;
  if (failed) {
    notShown(flow, entryId ? 'Change entry' : 'Add entry', `Back to ${TITLE.toLowerCase()}`, failed, () => drawEntry(flow, list, entryId, notices), notices);
    return;
  }
  const id = `entry-${++forms}`;
  const formNotice = el('div');
  const fields = form.fields;
  const errorFor = (name, controlId) => {
    const error = el('p', { className: 'sc-field__error', id: `${controlId}-error` });
    error.dataset.for = name;
    return error;
  };
  const labelled = (name, label, control, ...after) => {
    control.id ||= `${id}-${name}`;
    control.name = name;
    control.setAttribute('aria-describedby', [`${control.id}-error`, ...after.filter((part) => part.id).map((part) => part.id)].join(' '));
    return el('div', { className: 'sc-field' }, el('label', { htmlFor: control.id }, ...label), control, errorFor(name, control.id), ...after);
  };
  const text = (name, label, value, listId) => {
    const input = el('input', { className: 'sc-field__input', value: value ?? '', maxLength: form.maximumLength, autocomplete: 'off' });
    if (listId) input.setAttribute('list', listId);
    return labelled(name, [label], input);
  };
  const date = (name, label, value) => labelled(name, [label], el('input', { className: 'sc-field__input', type: 'date', value: value ?? '' }));
  const choice = (name, label, value, options, optional) => {
    const select = el('select', { className: 'sc-field__input' },
      ...(optional ? [el('option', { value: '', textContent: 'Not recorded' })] : []),
      ...options.map((option) => el('option', { value: option.code, textContent: option.name, selected: option.code === value })));
    return labelled(name, [label], select);
  };

  // The name, picked from the reference codes as the clinician types (the page's js/code-search.js).
  const codes = el('datalist', { id: `${id}-codes` });
  const status = el('span');
  status.setAttribute('aria-live', 'polite');
  // The web's Entry page's ids: the shared stylesheet gives the name, with its hint under it, a row of its own
  // (sc-formgrid), so the fields after it stay in line. One entry form is drawn at a time.
  const hint = el('p', { className: 'sc-field__hint', id: 'entry-name-hint' }, form.hint, status);
  const name = el('input', { id: 'entry-name', className: 'sc-field__input', value: fields.name ?? '', maxLength: form.maximumLength, autocomplete: 'off', required: true });
  name.setAttribute('list', codes.id);
  searchCodes(flow, name, codes, status, form.kind);
  const parts = [labelled('name', [`${form.label} `, el('span', { textContent: '(required)' })], name, hint), codes];
  if (list === 'allergies') {
    const reactions = el('datalist', { id: `${id}-reactions` }, ...form.reactions.map((reaction) => el('option', { value: reaction })));
    parts.push(text('reaction', 'Reaction', fields.reaction, reactions.id), reactions,
      choice('severity', 'Severity', fields.severity, form.severities, true),
      choice('criticality', 'Criticality', fields.criticality, form.criticalities, true));
  } else if (list === 'medications') {
    parts.push(text('dosage', 'Dosage', fields.dosage), date('started', 'Started', fields.started), date('stopped', 'Stopped', fields.stopped));
  } else {
    parts.push(date('onset', 'Onset', fields.onset));
  }
  parts.push(choice('status', 'Status', fields.status, form.statuses, false));
  if (list !== 'allergies') {
    // Marked by the rule, it can't be cleared; the server keeps the diagnosis sensitive either way.
    const box = el('input', { type: 'checkbox', id: `${id}-sensitive`, name: 'sensitive', checked: fields.sensitive || form.sensitiveByCode, disabled: form.sensitiveByCode });
    const boxHint = el('p', { className: 'sc-field__hint', id: `${id}-sensitive-hint`, textContent: form.sensitiveByCode ? 'Always sensitive for this code. Views are logged.' : 'Views are logged.' });
    box.setAttribute('aria-describedby', boxHint.id);
    parts.push(el('div', { className: 'sc-field' }, el('label', { className: 'sc-check', htmlFor: box.id }, box, ' Sensitive'), boxHint));
  }
  const submit = el('button', { className: 'sc-btn sc-btn--primary', textContent: `Save ${form.one}` });
  const element = el('form', { className: 'sc-form sc-formcard sc-formcard--wide sc-formgrid' }, formNotice, ...parts,
    el('div', { className: 'sc-actions' }, submit, action('Cancel', () => flow.back())));

  element.addEventListener('submit', async (event) => {
    event.preventDefault();
    const value = (field) => element.elements[field]?.value ?? null;
    const optional = (field) => value(field) || null;
    const sent = {
      name: value('name'), status: value('status'), reaction: optional('reaction'), severity: optional('severity'),
      criticality: optional('criticality'), dosage: optional('dosage'), started: optional('started'), stopped: optional('stopped'),
      onset: optional('onset'), sensitive: element.elements.sensitive?.checked ?? false,
      ...(form.newEntryId ? { newEntryId: form.newEntryId } : {}),
    };
    const answer = await busy(submit, () => ask('chart_save_entry', { patient: flow.patient.id, list, entry: entryId, fields: sent }));
    if (!flow.isOpen()) return;
    if (answer.value) {
      flow.changed = true;
      await showListsAfter(flow, [done(answer.value.notice)]);
      return;
    }
    const { failed } = answer;
    if (failed.kind === 'stopped') return;
    if (failed.kind === 'refused' && Object.keys(failed.fields).length) {
      const rest = showFields(element, failed.fields);
      formNotice.replaceChildren(failureNotice({ ...failed, words: rest || 'Fix the highlighted fields and try again.' }, 'Not saved.'));
      // The first field with an error, in the form's order.
      element.querySelector('[aria-invalid="true"]')?.focus();
      return;
    }
    if (failed.kind === 'unknown') {
      // It may have been saved: the lists as they are now, so the clinician sees.
      flow.changed = true;
      await showListsAfter(flow, [focused(failureNotice(failed, 'Not saved.'))]);
      return;
    }
    // Nothing saved (no server, the entry changed, or not one of their patients): the form keeps what was typed.
    const shown = focused(failureNotice(failed, 'Not saved.'));
    formNotice.replaceChildren(...(shown ? [shown] : []));
    shown?.focus();
  });

  flow.show(flow.backLink(`Back to ${TITLE.toLowerCase()}`), heading(form.heading), ...notices, element);
  if (!notices.length) name.focus();
}

// After a write from the entry form: the lists, fresh from the server, with what happened; the way back from them goes
// where the form's did.
function showListsAfter(flow, notices) {
  if (!flow.first) return flow.back(notices);
  return flow.replace((more) => drawLists(flow, false, more), notices);
}

// Fills `codes` with the reference codes matching what is typed, a moment after the typing stops: two characters at
// least. Nothing about the patient is sent. `status` says when nothing matches.
function searchCodes(flow, input, codes, status, kind) {
  let timer = 0;
  let latest = 0;
  const say = (text) => {
    if (status.textContent !== text) status.textContent = text;
  };
  input.addEventListener('input', () => {
    clearTimeout(timer);
    const typed = input.value.trim();
    if (typed.length < 2) {
      codes.replaceChildren();
      say('');
      return;
    }
    timer = setTimeout(async () => {
      const mine = ++latest;
      const { value: options, failed } = await ask('chart_codes', { kind, q: typed });
      if (mine !== latest || !flow.isOpen()) return;
      if (failed) {
        codes.replaceChildren();
        say(failed.kind === 'stopped' ? ' Signed out. Sign in again to see suggestions.' : ' Suggestions need the clinic\'s server or the cloud server.');
        return;
      }
      codes.replaceChildren(...options.map((option) => el('option', { value: option.name, label: option.label ?? '' })));
      say(options.length === 0 ? ' No matches.' : '');
    }, 250);
  });
}

async function drawHistory(flow, sensitive, notices) {
  flow.element.replaceChildren(heading(HISTORY), loading());
  const { value: history, failed } = await ask('chart_list_history', { patient: flow.patient.id, sensitive });
  if (!flow.isOpen()) return;
  const back = `Back to ${TITLE.toLowerCase()}`;
  if (failed) {
    notShown(flow, HISTORY, back, failed, () => drawHistory(flow, sensitive, notices), notices);
    return;
  }
  const again = (shown) => flow.replace((more) => drawHistory(flow, shown, more));
  const content = history.changes.length
    ? [el('div', { className: 'sc-table-wrap' }, el('table', { className: 'sc-table' },
      el('thead', {}, el('tr', {}, ...[['When', 'sc-table__fit'], ['By', 'sc-table__fit'], ['List', 'sc-table__fit'], ['Entry', ''], ['Change', '']]
        .map(([words, className]) => el('th', { scope: 'col', className, textContent: words })))),
      el('tbody', {}, ...history.changes.map((change) => el('tr', {},
        el('td', { className: 'sc-table__mono', textContent: when(change.changedAt, history.clinicTimeZone) }),
        el('td', { textContent: change.changedBy }),
        el('td', { textContent: change.list }),
        el('td', {}, el('strong', { textContent: change.entry })),
        el('td', {}, ...change.change.map((line) => el('div', { textContent: line })))))))),
    ...(history.more ? [el('p', { className: 'sc-muted', textContent: `Latest ${history.limit} changes.` })] : [])]
    : [el('p', { className: 'sc-empty', textContent: 'No changes.' })];
  flow.show(flow.backLink(back), heading(HISTORY), ...notices,
    ...sensitiveNotice(history, again, (count) => `${count} ${count === 1 ? 'change is' : 'changes are'} not shown. `),
    ...content);
}
