// The chart's lists screens, as the web shows them: the allergies, medications and diagnoses with each entry's
// "Change" and each list's "Add" (Chart.cshtml), "Record no known allergies", the entry form with its code search
// (Lists/Entry.cshtml, js/code-search.js), and the lists' history (Lists/History.cshtml). Opened from the chart: "Add …"
// in each list's panel, and the lists themselves from the row under the banner. The server holds every rule and word
// (DesktopChartEditingApi); nothing is kept here.

import { answerNotice, asAnswer, busy, button, cell, el, empty, failureNotice, field, focusAnswer, link, loading, muted, notice, showFields, table, tag, title } from '../dom.js';
import { clinicDay, clinicTime, plainDate } from '../time.js';
import { ask } from '../admin/common.js';
import { registerChartAction } from '../patients/actions.js';
import { Flow, action, missing, writeFailed } from './flow.js';

const TITLE = 'Allergies, medications and diagnoses';
const HISTORY = 'History of allergies, medications and diagnoses';
// One entry of each list, as its form's heading names it ("Add allergy").
const ONE = { allergies: 'allergy', medications: 'medication', diagnoses: 'diagnosis' };

// A screen's heading, which takes the focus when it opens.
const heading = (words) => title(2, words);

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
  if (shown) flow.show(flow.backLink(back), heading(title), ...notices, asAnswer(shown));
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
  const again = (shown) => flow.toggle((more) => drawLists(flow, shown, more), '[data-toggle="sensitive"]');
  // Under break-the-glass access the server says the lists can't be changed: no way to add or change is offered.
  const add = (list, label) => (lists.canChange
    ? [el('p', { className: 'sc-actions' }, link(label, () => flow.go((more) => drawEntry(flow, list, null, more)), 'sc-btn sc-btn--compact'))]
    : []);
  const change = (list, entry) => {
    if (!lists.canChange) return [];
    const changing = action('Change', () => flow.go((more) => drawEntry(flow, list, entry.id, more)));
    changing.setAttribute('aria-label', `Change: ${entry.display}`);
    return [el('span', { className: 'sc-list__actions' }, changing)];
  };
  const item = (list, entry, ...main) => el('li', {}, el('span', { className: 'sc-list__main' }, ...main), ...change(list, entry));
  const tagged = (text, tone) => [' ', tag(text, tone)];

  const allergies = [];
  if (lists.allergies.length) {
    allergies.push(el('ul', { className: 'sc-list' }, ...lists.allergies.map((allergy) => item('allergies', allergy,
      el('strong', { textContent: allergy.display }), ...(allergy.reaction ? [`: ${allergy.reaction}`] : []),
      ...(allergy.highRisk ? tagged('High risk', 'danger') : [])))));
  } else if (lists.allergyStatus === 'none-known') {
    const by = lists.noKnownAllergiesRecordedBy ? ` by ${lists.noKnownAllergiesRecordedBy}` : '';
    allergies.push(el('p', { textContent: `No known allergies (recorded ${clinicDay(lists.noKnownAllergiesRecordedAt, lists.clinicTimeZone)}${by}).` }));
  } else {
    allergies.push(muted('No allergy information recorded.'));
    if (lists.canChange) {
      const record = button('Record no known allergies', () => recordNoneKnown(flow, record, sensitive), 'sc-btn sc-btn--compact');
      allergies.push(el('p', {}, record));
    }
  }
  const medications = lists.medications.length
    ? [el('ul', { className: 'sc-list' }, ...lists.medications.map((medication) => item('medications', medication,
      el('strong', { textContent: medication.display }), ...(medication.dosage ? [`: ${medication.dosage}`] : []),
      ...(medication.sensitive ? tagged('Sensitive', 'warning') : []))))]
    : [muted('No active medications.')];
  const diagnoses = lists.diagnoses.length
    ? [el('ul', { className: 'sc-list' }, ...lists.diagnoses.map((diagnosis) => item('diagnoses', diagnosis,
      el('strong', { textContent: diagnosis.display }), ...(diagnosis.code ? [` (${diagnosis.code})`] : []),
      ...(diagnosis.onsetDate ? [` since ${plainDate(diagnosis.onsetDate)}`] : []),
      ...(diagnosis.sensitive ? tagged('Sensitive', 'warning') : []))))]
    : [muted('No active diagnoses.')];

  flow.show(
    flow.backLink('Back to chart'),
    heading(TITLE),
    ...notices,
    ...sensitiveNotice(lists, again, (count) => `${count} ${count === 1 ? 'diagnosis or medication is' : 'diagnoses or medications are'} not shown. `),
    // As the chart's column of standing facts (sc-chart): each panel's "Add …" on the right of its title.
    el('div', { className: 'sc-chart' }, el('div', { className: 'sc-chart__col' },
      panel('Allergies', ...add('allergies', 'Add allergy'), ...allergies),
      panel('Medications', ...add('medications', 'Add medication'), ...medications),
      panel('Diagnoses', ...add('diagnoses', 'Add diagnosis'), ...diagnoses),
      el('p', { className: 'sc-chart__more' }, action(HISTORY, () => flow.go((more) => drawHistory(flow, lists.sensitiveShown, more)))))),
  );
}

function panel(title, ...content) {
  const id = `chart-editing-${title.toLowerCase()}-${++forms}`;
  const section = el('section', { className: 'sc-panel' }, el('h3', { className: 'sc-panel__title', id, textContent: title }), ...content);
  section.setAttribute('aria-labelledby', id);
  return section;
}

// Sensitive items shown, with the way to hide them; or hidden and counted, with the way to show them (logged). The
// toggle is a link, as on the web's pages and the forms screen, and keeps the focus once the screen is drawn again.
function sensitiveNotice(answer, again, hiddenWords) {
  const toggle = (words, shown) => {
    const control = action(words, () => again(shown));
    control.dataset.toggle = 'sensitive';
    return control;
  };
  const standing = (state, words, control) => {
    const shown = notice(state, words, 'info');
    shown.append(control);
    return [shown];
  };
  if (answer.sensitiveShown) return standing('Sensitive items shown.', 'Your view is logged. ', toggle('Hide sensitive items', false));
  if (answer.sensitiveHidden > 0) return standing('Sensitive items hidden.', hiddenWords(answer.sensitiveHidden), toggle('Show sensitive items', true));
  return [];
}

async function recordNoneKnown(flow, control, sensitive) {
  const answer = await busy(control, () => ask('chart_no_known_allergies', { patient: flow.patient.id }));
  if (!flow.isOpen()) return;
  if (answer.value) {
    flow.wrote();
    await flow.replace((notices) => drawLists(flow, sensitive, notices), [answerNotice('Saved.', answer.value.notice)]);
    return;
  }
  const { failed } = answer;
  if (failed.kind === 'stopped') return;
  if (failed.kind === 'unknown') flow.wrote();
  // The lists as they are now, with what happened.
  await flow.replace((notices) => drawLists(flow, sensitive, notices), [writeFailed(failed, 'Not saved.', 'Check the allergies before recording again.')]);
}

// The entry form: a new entry of `list`, or the entry `entryId`.
async function drawEntry(flow, list, entryId, notices) {
  const named = `${entryId ? 'Change' : 'Add'} ${ONE[list]}`;
  flow.element.replaceChildren(heading(named), loading());
  const { value: form, failed } = await ask('chart_entry', { patient: flow.patient.id, list, entry: entryId });
  if (!flow.isOpen()) return;
  if (failed) {
    notShown(flow, named, `Back to ${TITLE.toLowerCase()}`, failed, () => drawEntry(flow, list, entryId, notices), notices);
    return;
  }
  const id = `entry-${++forms}`;
  const formNotice = el('div');
  const fields = form.fields;
  const text = (name, label, value, listId) => {
    const input = el('input', { value: value ?? '', maxLength: form.maximumLength, autocomplete: 'off' });
    if (listId) input.setAttribute('list', listId);
    return field(label, name, input);
  };
  const date = (name, label, value) => field(label, name, el('input', { type: 'date', value: value ?? '' }));
  const choice = (name, label, value, options, optional) => field(label, name, el('select', {},
    ...(optional ? [el('option', { value: '', textContent: 'Not recorded' })] : []),
    ...options.map((option) => el('option', { value: option.code, textContent: option.name, selected: option.code === value }))));

  // The name, picked from the reference codes as the clinician types (the page's js/code-search.js).
  const codes = el('datalist', { id: `${id}-codes` });
  const status = el('span');
  status.setAttribute('aria-live', 'polite');
  // The web's Entry page's ids: the shared stylesheet gives the name, with its hint under it, a row of its own
  // (sc-formgrid), so the fields after it stay in line. One entry form is drawn at a time.
  const hint = el('p', { className: 'sc-field__hint', id: 'entry-name-hint' }, form.hint, status);
  const name = el('input', { value: fields.name ?? '', maxLength: form.maximumLength, autocomplete: 'off' });
  name.setAttribute('list', codes.id);
  searchCodes(flow, name, codes, status, form.kind);
  const nameField = field(form.label, 'name', name, { required: true, id: 'entry-name' });
  nameField.append(hint);
  name.setAttribute('aria-describedby', 'entry-name-error entry-name-hint');
  const parts = [nameField, codes];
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
  // The guide's validation, not the browser's: the messages beside the fields, the page's words (ChartEntries).
  const element = el('form', { className: 'sc-form sc-formcard sc-formcard--wide sc-formgrid', noValidate: true }, formNotice, ...parts,
    el('div', { className: 'sc-actions' }, submit, action('Cancel', () => flow.back())));

  element.addEventListener('submit', async (event) => {
    event.preventDefault();
    const value = (field) => element.elements[field]?.value ?? null;
    const optional = (field) => value(field) || null;
    if (missing(element, formNotice, [['name', !name.value.trim(), `${form.label} is required.`]])) return;
    const sent = {
      name: value('name'), status: value('status'), reaction: optional('reaction'), severity: optional('severity'),
      criticality: optional('criticality'), dosage: optional('dosage'), started: optional('started'), stopped: optional('stopped'),
      onset: optional('onset'), sensitive: element.elements.sensitive?.checked ?? false,
      ...(form.newEntryId ? { newEntryId: form.newEntryId } : {}),
    };
    const answer = await busy(submit, () => ask('chart_save_entry', { patient: flow.patient.id, list, entry: entryId, fields: sent }));
    if (!flow.isOpen()) return;
    if (answer.value) {
      flow.wrote();
      await showListsAfter(flow, [answerNotice(answer.value.notice)]);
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
      flow.wrote();
      await showListsAfter(flow, [writeFailed(failed, 'Not saved.', `Check the ${list} before saving again.`)]);
      return;
    }
    // Nothing saved (no server, the entry changed, or not one of their patients): the form keeps what was typed.
    const shown = writeFailed(failed, 'Not saved.');
    formNotice.replaceChildren(...(shown ? [shown] : []));
    focusAnswer(formNotice);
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
        say(failed.kind === 'stopped' ? ' Signed out. Sign in again to see suggestions.' : failed.kind === 'unreachable' ? ' Offline. No suggestions.' : ' No suggestions.');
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
  const again = (shown) => flow.toggle((more) => drawHistory(flow, shown, more), '[data-toggle="sensitive"]');
  const zone = history.clinicTimeZone;
  // As the web's History: who and which list on one line each (sc-table__fit); the entry and the change take the rest.
  const content = history.changes.length
    ? [table('', [['When', 'sc-table__fit'], ['By', 'sc-table__fit'], ['List', 'sc-table__fit'], ['Entry'], ['Change']],
      history.changes.map((change) => el('tr', {},
        cell('sc-table__mono', clinicTime(change.changedAt, zone)),
        cell('sc-table__fit', change.changedBy),
        cell('sc-table__fit', change.list),
        cell('', el('strong', { textContent: change.entry })),
        cell('', ...change.change.map((line) => el('div', { textContent: line })))))),
    ...(history.more ? [muted(`Latest ${history.limit} changes.`)] : [])]
    : [empty('No changes.')];
  flow.show(flow.backLink(back), heading(HISTORY), ...notices,
    ...sensitiveNotice(history, again, (count) => `${count} ${count === 1 ? 'change is' : 'changes are'} not shown. `),
    ...content);
}
