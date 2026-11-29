// The vital signs screens, opened from the chart's Vital signs panel, as the web's pages show them (Vitals/Index.cshtml,
// Vitals/Error.cshtml, _Trend.cshtml): recording a set, the flowsheet, the trends' values, and marking a set entered in
// error. The server holds every rule and word (DesktopChartEditingApi); a field's message comes back by its LOINC code
// and is shown beside it. Nothing is kept here.

import { answerNotice, asAnswer, busy, el, failureNotice, field, focusAnswer, loading, muted, notice, showFields, title, trendFigure } from '../dom.js';
import { clinicTime } from '../time.js';
import { ask } from '../admin/common.js';
import { registerChartAction } from '../patients/actions.js';
import { Flow, action, missing, writeFailed } from './flow.js';

registerChartAction({
  id: 'vitals',
  label: 'Flowsheet, trends and recording',
  panel: 'vitals',
  open(patient, screen) {
    const flow = new Flow(patient, screen);
    flow.go((notices) => drawFlowsheet(flow, {}, notices));
  },
});

let forms = 0;

// A screen's heading, which takes the focus when it opens.
const heading = (words) => title(2, words);

// Where to look before recording or marking again, when a write wasn't confirmed.
const CHECK_RECORDED = 'Check the flowsheet before recording again.';
const CHECK_MARKED = 'Check the flowsheet before marking again.';

async function drawFlowsheet(flow, options, notices) {
  flow.element.replaceChildren(heading('Vital signs'), loading());
  const { value: sheet, failed } = await ask('chart_vitals', {
    patient: flow.patient.id, earlier: !!options.earlier, showErrors: !!options.showErrors,
  });
  if (!flow.isOpen()) return;
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', () => drawFlowsheet(flow, options, notices));
    // Stopped: the lock or the sign-in takes over, and nothing is left here.
    if (shown) flow.show(flow.backLink('Back to chart'), heading('Vital signs'), ...notices, asAnswer(shown));
    else flow.element.replaceChildren();
    return;
  }
  // A toggle draws the screen again with other options, the focus staying on it.
  const again = (changed, toggle) => flow.toggle((more) => drawFlowsheet(flow, { ...options, ...changed }, more), `[data-toggle="${toggle}"]`);
  flow.show(
    flow.backLink('Back to chart'),
    heading('Vital signs'),
    ...notices,
    ...recording(flow, sheet, options),
    el('h3', { textContent: 'Flowsheet' }),
    flowsheet(flow, sheet),
    ...more(sheet, again),
    ...trends(sheet),
  );
}

// The form, first, as on the page; or why there is none.
function recording(flow, sheet, options) {
  if (!sheet.onPanel) {
    return [el('div', { className: 'sc-sheet' }, el('h3', { textContent: 'Record vital signs' }),
      muted('To record vital signs, add this patient to My patients.'))];
  }
  if (!sheet.canRecord) return [notice('Read-only.', "Recording vital signs needs the clinic's server.", 'warning')];
  const id = `vitals-${++forms}`;
  const formNotice = el('div');
  const inputs = sheet.fields.map((sign) => [sign, el('input', { inputMode: 'decimal', autocomplete: 'off' })]);
  const taken = el('input', { type: 'datetime-local', value: sheet.takenAt });
  // Each reading's field with its unit after the label, "Systolic (mmHg)", as "(required)" is drawn (dom.js field).
  const reading = (sign, input) => {
    const shown = field(sign.label, sign.code, input, { id: `${id}-${sign.code}` });
    shown.querySelector('label').append(' ', el('span', { textContent: `(${sign.unit})` }));
    return shown;
  };
  const submit = el('button', { className: 'sc-btn sc-btn--primary', textContent: 'Record vital signs' });
  // After a try that wasn't confirmed: that it may have been recorded, beside each later answer.
  const earlier = () => (options.uncertain ? [notice('Not confirmed.', CHECK_RECORDED, 'warning')] : []);
  // The guide's validation, not the browser's: the messages beside the fields, the page's words (VitalSigns).
  const form = el('form', { className: 'sc-form sc-form--wide', noValidate: true }, formNotice,
    el('div', { className: 'sc-vitals-fields' },
      ...inputs.map(([sign, input]) => reading(sign, input)),
      field(`Taken (${sheet.clockName})`, 'takenAt', taken, { required: true, id: `${id}-taken` })),
    el('div', { className: 'sc-actions' }, submit));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    if (missing(form, formNotice, [['takenAt', !taken.value, 'Taken is required.']])) {
      flow.clearAnswers();
      formNotice.append(...earlier());
      return;
    }
    const values = Object.fromEntries(inputs.map(([field, input]) => [field.code, input.value.trim()]).filter(([, value]) => value));
    const answer = await busy(submit, () => ask('chart_record_vitals', { patient: flow.patient.id, values, takenAt: taken.value }));
    if (!flow.isOpen()) return;
    if (answer.value) {
      flow.wrote();
      await flow.replace((notices) => drawFlowsheet(flow, { ...options, uncertain: false }, notices), [answerNotice(answer.value.notice)]);
      return;
    }
    const { failed } = answer;
    if (failed.kind === 'stopped') return;
    if (failed.kind === 'refused' && Object.keys(failed.fields).length) {
      // The page's words: the whole form's own, or "Fix the highlighted fields".
      const rest = showFields(form, failed.fields);
      flow.clearAnswers();
      formNotice.replaceChildren(failureNotice({ ...failed, words: rest || 'Fix the highlighted fields and try again.' }, 'Not saved.'), ...earlier());
      // The first field that is wrong; the first field when what is wrong is the whole form; the time when only it is.
      (form.querySelector('[aria-invalid="true"]') ?? inputs[0][1]).focus();
      return;
    }
    if (failed.kind === 'unknown') flow.wrote();
    if (failed.kind === 'unreachable') {
      // Nothing happened: what was typed stays, to send again once a server answers.
      flow.clearAnswers();
      formNotice.replaceChildren(writeFailed(failed, 'Not saved.'), ...earlier());
      focusAnswer(formNotice);
      return;
    }
    // Not confirmed, or refused for a rule: the flowsheet as it is now, so the clinician sees whether it was recorded.
    // Not confirmed, the form keeps saying so beside whatever the next try answers ("Vital signs are already recorded
    // for that time." when it was), until the screen is left.
    const uncertain = failed.kind === 'unknown' || !!options.uncertain;
    await flow.replace((notices) => drawFlowsheet(flow, { ...options, uncertain }, notices), [writeFailed(failed, 'Not saved.', CHECK_RECORDED)]);
  });
  return [el('div', { className: 'sc-sheet' }, el('h3', { textContent: 'Record vital signs' }), form)];
}

function flowsheet(flow, sheet) {
  if (!sheet.rows.length) return el('p', { className: 'sc-empty', textContent: 'No vital signs.' });
  const zone = sheet.clinicTimeZone;
  const caption = sheet.sets.length === 1 ? 'The latest set of vital signs.' : `The latest ${sheet.sets.length} sets of vital signs, newest first.`;
  const head = el('tr', {}, el('th', { scope: 'col', className: 'sc-table__fit', textContent: 'Vital sign' }),
    ...sheet.sets.map((set) => el('th', { scope: 'col', className: 'sc-table__mono', textContent: clinicTime(set.takenAt, zone) })));
  const rows = sheet.rows.map((row) => el('tr', {},
    el('th', { scope: 'row' }, `${row.name} `, el('span', { className: 'sc-muted', textContent: `(${row.unit ?? ''})` })),
    ...row.cells.map((cell) => {
      const td = el('td', { className: 'sc-table__mono' });
      if (cell.shown) td.append(cell.shown);
      for (const flag of cell.flags) td.append(' ', el('span', { className: 'sc-tag sc-tag--warning', textContent: flag }));
      for (const wrong of cell.inError) {
        const struck = el('span', { className: 'sc-struck' }, el('s', { textContent: wrong.shown }), ' ',
          el('span', { className: 'sc-struck__reason', textContent: `entered in error: ${wrong.reason ?? ''}` }));
        struck.dataset.inError = '';
        td.append(' ', struck);
      }
      return td;
    })));
  const table = el('table', { className: 'sc-table' },
    el('caption', { className: 'sc-visually-hidden', textContent: `${caption} Times are ${sheet.clockName}.` }),
    el('thead', {}, head), el('tbody', {}, ...rows));
  table.dataset.flowsheet = '';
  if (sheet.canRecord) {
    // A reading is never deleted or edited: a wrong one is marked entered in error, a set at a time. The link stays on
    // one line (sc-table__fit); the wide table scrolls sideways in its wrap instead.
    table.append(el('tfoot', {}, el('tr', {}, el('th', { scope: 'row', textContent: 'Actions' }),
      ...sheet.sets.map((set) => el('td', { className: 'sc-table__fit' }, ...(set.markable
        ? [action('Mark as entered in error', () => flow.go((notices) => drawMark(flow, set.at, notices)), `, the set taken ${clinicTime(set.takenAt, zone)}`)]
        : []))))));
  }
  return el('div', { className: 'sc-table-wrap sc-table-wrap--wide' }, table);
}

// A link that shows or hides part of the flowsheet, found again by `name` once it is drawn again.
function toggle(words, onClick, name) {
  const control = action(words, onClick);
  control.dataset.toggle = name;
  return control;
}

// The earlier sets, and the entries in error, shown or not.
function more(sheet, again) {
  const parts = [];
  if (sheet.moreSets || sheet.earlier) {
    parts.push(el('p', { className: 'sc-muted' }, sheet.earlier
      ? toggle(`Show the latest ${sheet.columns} sets only`, () => again({ earlier: false }, 'earlier'), 'earlier')
      : toggle('Show earlier sets', () => again({ earlier: true }, 'earlier'), 'earlier')));
  }
  if (sheet.inError > 0) {
    const one = sheet.inError === 1;
    const words = sheet.showErrors
      ? `${sheet.inError} ${one ? 'reading entered in error is' : 'readings entered in error are'} shown. `
      : `${sheet.inError} ${one ? 'reading entered in error is' : 'readings entered in error are'} not shown. `;
    parts.push(el('p', { className: 'sc-muted' }, words, sheet.showErrors
      ? toggle('Hide entries in error', () => again({ showErrors: false }, 'errors'), 'errors')
      : toggle('Show entries in error', () => again({ showErrors: true }, 'errors'), 'errors')));
  }
  return parts;
}

// Each trend's sentence and every value, as the page's table under its chart lists them (dom.js trendFigure).
function trends(sheet) {
  if (!sheet.trends.length) return [];
  return [el('h3', { textContent: 'Trends' }), el('div', { className: 'sc-trends' }, ...sheet.trends.map((trend) => trendFigure({
    code: trend.code, title: trend.title, unit: trend.unit, chart: trend.chart, summary: trend.summary, note: trend.shapes,
    clockName: sheet.clockName,
    rows: trend.values.map((value) => [clinicTime(value.takenAt, sheet.clinicTimeZone), `${value.shown}${value.flag ? `, ${value.flag}` : ''}`]),
  })))];
}

// Marking readings of one set entered in error, with a reason.
async function drawMark(flow, at, notices) {
  const title = 'Mark as entered in error';
  flow.element.replaceChildren(heading(title), loading());
  const { value: set, failed } = await ask('chart_vital_set', { patient: flow.patient.id, at });
  if (!flow.isOpen()) return;
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', () => drawMark(flow, at, notices));
    if (shown) flow.show(flow.backLink('Back to vital signs'), heading(title), ...notices, asAnswer(shown));
    else flow.element.replaceChildren();
    return;
  }
  if (!set.readings.length) {
    // Nothing of the set stands now: the flowsheet, as the page goes back to it.
    await flow.back();
    return;
  }
  const id = `mark-${++forms}`;
  const formNotice = el('div');
  const chosenError = el('p', { className: 'sc-field__error', id: `${id}-chosen-error` });
  chosenError.dataset.for = 'chosen';
  const readings = el('fieldset', { className: 'sc-stack' }, el('legend', { textContent: 'Readings' }),
    ...set.readings.map((reading) => el('label', { className: 'sc-check', htmlFor: `${id}-${reading.id}` },
      el('input', { type: 'checkbox', id: `${id}-${reading.id}`, name: 'chosen', value: reading.id }),
      ` ${reading.name} `, el('span', { className: 'sc-table__mono', textContent: `${reading.shown} ${reading.unit ?? ''}`.trim() }))),
    chosenError);
  readings.setAttribute('aria-describedby', chosenError.id);
  const reason = el('input', { maxLength: 500, autocomplete: 'off' });
  // The web page's button (Vitals/Error.cshtml): the primary one, "This can't be undone." under the reason.
  const submit = el('button', { className: 'sc-btn sc-btn--primary', textContent: 'Mark as entered in error' });
  // The guide's validation, not the browser's: the messages beside the fields, the page's words (VitalSigns).
  const form = el('form', { className: 'sc-form sc-form--wide', noValidate: true }, formNotice, readings,
    field('Reason', 'reason', reason, { required: true, id: `${id}-reason` }),
    el('p', { className: 'sc-muted', textContent: 'This can\'t be undone.' }),
    el('div', { className: 'sc-actions' }, submit, action('Cancel', () => flow.back())));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const chosen = [...form.querySelectorAll('input[name="chosen"]:checked')].map((box) => box.value);
    if (missing(form, formNotice, [['chosen', !chosen.length, 'Select at least one reading.'], ['reason', !reason.value.trim(), 'Reason is required.']])) return;
    const answer = await busy(submit, () => ask('chart_mark_in_error', { patient: flow.patient.id, at, chosen, reason: reason.value }));
    if (!flow.isOpen()) return;
    if (answer.value) {
      flow.wrote();
      await flow.back([answerNotice('Entered in error.')]);
      return;
    }
    const { failed } = answer;
    if (failed.kind === 'stopped') return;
    if (failed.kind === 'refused' && Object.keys(failed.fields).length) {
      const rest = showFields(form, failed.fields);
      const words = rest || Object.values(failed.fields).flat().join(' ');
      formNotice.replaceChildren(failureNotice({ ...failed, words }, 'Not saved.'));
      (failed.fields.chosen ? form.querySelector('input[name="chosen"]') : reason).focus();
      return;
    }
    if (failed.kind === 'unreachable') {
      formNotice.replaceChildren(writeFailed(failed, 'Not saved.'));
      focusAnswer(formNotice);
      return;
    }
    if (failed.kind === 'unknown') flow.wrote();
    // Not confirmed, or refused: the flowsheet as it is now, with why.
    await flow.back([writeFailed(failed, 'Not saved.', CHECK_MARKED)]);
  });
  flow.show(flow.backLink('Back to vital signs'), heading(title), ...notices,
    el('div', { className: 'sc-formcard sc-formcard--wide' },
      el('p', { className: 'sc-prose' }, 'Set taken ', el('strong', { textContent: clinicTime(set.takenAt, set.clinicTimeZone) }), '.'), form));
}
