// The vital signs screens, opened from the chart's Vital signs panel, as the web's pages show them (Vitals/Index.cshtml,
// Vitals/Error.cshtml, _Trend.cshtml): recording a set, the flowsheet, the trends' values, and marking a set entered in
// error. The server holds every rule and word (DesktopChartEditingApi); a field's message comes back by its LOINC code
// and is shown beside it. Nothing is kept here.

import { el } from '../dom.js';
import { ask, busy, failureNotice, loading, showFields } from '../admin/common.js';
import { registerChartAction } from '../patients/actions.js';
import { Flow, action, done, focused, heading, when } from './flow.js';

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

async function drawFlowsheet(flow, options, notices) {
  flow.element.replaceChildren(heading('Vital signs'), loading());
  const { value: sheet, failed } = await ask('chart_vitals', {
    patient: flow.patient.id, earlier: !!options.earlier, showErrors: !!options.showErrors,
  });
  if (!flow.isOpen()) return;
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', () => drawFlowsheet(flow, options, notices));
    // Stopped: the lock or the sign-in takes over, and nothing is left here.
    if (shown) flow.show(flow.backLink('Back to chart'), heading('Vital signs'), ...notices, focused(shown));
    else flow.element.replaceChildren();
    return;
  }
  const again = (changed) => flow.replace((more) => drawFlowsheet(flow, { ...options, ...changed }, more));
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
      el('p', { className: 'sc-muted', textContent: 'To record vital signs, add this patient to My patients.' }))];
  }
  if (!sheet.canRecord) {
    return [el('p', { className: 'sc-notice sc-notice--info' }, el('span', { className: 'sc-notice__state', textContent: 'Read only.' }),
      ' Recording vital signs needs the clinic\'s server.')];
  }
  const id = `vitals-${++forms}`;
  const formNotice = el('div');
  const inputs = sheet.fields.map((field) => {
    const input = el('input', { className: 'sc-field__input', id: `${id}-${field.code}`, name: field.code, inputMode: 'decimal', autocomplete: 'off' });
    return [field, input];
  });
  const taken = el('input', { className: 'sc-field__input', id: `${id}-taken`, name: 'takenAt', type: 'datetime-local', value: sheet.takenAt, required: true });
  const fieldOf = (label, input, extra) => {
    const error = el('p', { className: 'sc-field__error', id: `${input.id}-error` });
    error.dataset.for = input.name;
    input.setAttribute('aria-describedby', error.id);
    return el('div', { className: 'sc-field' }, el('label', { htmlFor: input.id }, `${label} `, el('span', { textContent: extra })), input, error);
  };
  const submit = el('button', { className: 'sc-btn sc-btn--primary', textContent: 'Record vital signs' });
  // After a try that wasn't confirmed: that it may have been recorded, beside each later answer.
  const earlier = () => (options.uncertain
    ? [failureNotice({ kind: 'unknown', words: `An earlier try may have been recorded. ${options.uncertain}` }, 'Not confirmed.')]
    : []);
  const form = el('form', { className: 'sc-form sc-form--wide' }, formNotice,
    el('div', { className: 'sc-vitals-fields' },
      ...inputs.map(([field, input]) => fieldOf(field.label, input, `(${field.unit})`)),
      fieldOf(`Taken (${sheet.clockName})`, taken, '(required)')),
    el('div', { className: 'sc-actions' }, submit));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const values = Object.fromEntries(inputs.map(([field, input]) => [field.code, input.value.trim()]).filter(([, value]) => value));
    const answer = await busy(submit, () => ask('chart_record_vitals', { patient: flow.patient.id, values, takenAt: taken.value }));
    if (!flow.isOpen()) return;
    if (answer.value) {
      flow.changed = true;
      await flow.replace((notices) => drawFlowsheet(flow, { ...options, uncertain: null }, notices), [done(answer.value.notice)]);
      return;
    }
    const { failed } = answer;
    if (failed.kind === 'stopped') return;
    if (failed.kind === 'refused' && Object.keys(failed.fields).length) {
      // The page's words: the whole form's own, or "Fix the highlighted fields".
      const rest = showFields(form, failed.fields);
      formNotice.replaceChildren(failureNotice({ ...failed, words: rest || 'Fix the highlighted fields and try again.' }, 'Not saved.'), ...earlier());
      // The first field that is wrong; the first field when what is wrong is the whole form; the time when only it is.
      (form.querySelector('[aria-invalid="true"]') ?? inputs[0][1]).focus();
      return;
    }
    if (failed.kind === 'unknown') flow.changed = true;
    if (failed.kind === 'unreachable') {
      // Nothing happened: what was typed stays, to send again once a server answers.
      formNotice.replaceChildren(failureNotice(failed, 'Not saved.'), ...earlier());
      return;
    }
    // Not confirmed, or refused for a rule: the flowsheet as it is now, so the clinician sees whether it was recorded.
    // Not confirmed, the form keeps saying so beside whatever the next try answers ("Vital signs are already recorded
    // for that time." when it was), until the screen is left.
    const uncertain = failed.kind === 'unknown' ? failed.words : options.uncertain;
    await flow.replace((notices) => drawFlowsheet(flow, { ...options, uncertain }, notices), [focused(failureNotice(failed, 'Not saved.'))]);
  });
  return [el('div', { className: 'sc-sheet' }, el('h3', { textContent: 'Record vital signs' }), form)];
}

function flowsheet(flow, sheet) {
  if (!sheet.rows.length) return el('p', { className: 'sc-empty', textContent: 'No vital signs.' });
  const zone = sheet.clinicTimeZone;
  const caption = sheet.sets.length === 1 ? 'The latest set of vital signs.' : `The latest ${sheet.sets.length} sets of vital signs, newest first.`;
  const head = el('tr', {}, el('th', { scope: 'col', className: 'sc-table__fit', textContent: 'Vital sign' }),
    ...sheet.sets.map((set) => el('th', { scope: 'col', className: 'sc-table__mono', textContent: when(set.takenAt, zone) })));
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
    // A reading is never deleted or edited: a wrong one is marked entered in error, a set at a time.
    table.append(el('tfoot', {}, el('tr', {}, el('th', { scope: 'row', textContent: 'Actions' }),
      ...sheet.sets.map((set) => el('td', {}, ...(set.markable
        ? [action('Mark as entered in error', () => flow.go((notices) => drawMark(flow, set.at, notices)), `, the set taken ${when(set.takenAt, zone)}`)]
        : []))))));
  }
  return el('div', { className: 'sc-table-wrap sc-table-wrap--wide' }, table);
}

// The earlier sets, and the entries in error, shown or not.
function more(sheet, again) {
  const parts = [];
  if (sheet.moreSets || sheet.earlier) {
    parts.push(el('p', { className: 'sc-muted' }, sheet.earlier
      ? action(`Show the latest ${sheet.columns} sets only`, () => again({ earlier: false }))
      : action('Show earlier sets', () => again({ earlier: true }))));
  }
  if (sheet.inError > 0) {
    const one = sheet.inError === 1;
    const words = sheet.showErrors
      ? `${sheet.inError} ${one ? 'reading entered in error is' : 'readings entered in error are'} shown. `
      : `${sheet.inError} ${one ? 'reading entered in error is' : 'readings entered in error are'} not shown. `;
    parts.push(el('p', { className: 'sc-muted' }, words, sheet.showErrors
      ? action('Hide entries in error', () => again({ showErrors: false }))
      : action('Show entries in error', () => again({ showErrors: true }))));
  }
  return parts;
}

// Each trend's sentence and every value, as the page's table under its chart lists them.
function trends(sheet) {
  if (!sheet.trends.length) return [];
  return [el('h3', { textContent: 'Trends' }), el('div', { className: 'sc-trends' }, ...sheet.trends.map((trend) => {
    const figure = el('figure', { className: 'sc-trend' },
      el('figcaption', { className: 'sc-trend__title', textContent: `${trend.title}${trend.unit ? ` (${trend.unit})` : ''}` }),
      ...(trend.chart ? [chart(trend)] : []),
      el('p', { className: 'sc-trend__summary' }, trend.summary,
        ...(trend.shapes ? [el('span', { className: 'sc-visually-hidden', textContent: ` ${trend.shapes}` })] : [])),
      el('details', { className: 'sc-trend__values' }, el('summary', { textContent: 'The values as a table' }),
        el('div', { className: 'sc-table-wrap' }, el('table', { className: 'sc-table' },
          el('thead', {}, el('tr', {}, el('th', { scope: 'col', textContent: `Taken (${sheet.clockName})` }), el('th', { scope: 'col', textContent: 'Value' }))),
          el('tbody', {}, ...trend.values.map((value) => el('tr', {},
            el('td', { className: 'sc-table__mono', textContent: when(value.takenAt, sheet.clinicTimeZone) }),
            el('td', { className: 'sc-table__mono', textContent: `${value.shown}${value.flag ? `, ${value.flag}` : ''}` }))))))));
    figure.dataset.trend = trend.code;
    return figure;
  }))];
}

// A trend's chart as the page draws it (_Trend.cshtml), in its coordinates, which the server works out: the reference
// range as a band behind the line, each value a circle, or a diamond when flagged, so a shape says it as well as a
// color. Colored by the stylesheet's trend components; the sentence and the table under it say every number.
const SVG = 'http://www.w3.org/2000/svg';

function svg(tag, attributes) {
  const element = document.createElementNS(SVG, tag);
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, value);
  return element;
}

function chart(trend) {
  const { width, height, band, line, points } = trend.chart;
  const drawing = svg('svg', {
    class: 'sc-trend__chart', viewBox: `0 0 ${width} ${height}`, role: 'img',
    'aria-label': `Chart of ${trend.title.toLowerCase()}, described under it`, focusable: 'false',
  });
  if (band) drawing.append(svg('rect', { class: 'sc-trend__range', x: '0', y: band.y, width: String(width), height: band.height }));
  drawing.append(svg('polyline', { class: 'sc-trend__line', points: line }));
  for (const point of points) {
    const [x, y] = [Number(point.x), Number(point.y)];
    drawing.append(point.outside
      ? svg('rect', { class: 'sc-trend__point sc-trend__point--outside', x: String(x - 4), y: String(y - 4), width: '8', height: '8', transform: `rotate(45 ${point.x} ${point.y})` })
      : svg('circle', { class: 'sc-trend__point', cx: point.x, cy: point.y, r: '3.5' }));
  }
  return drawing;
}

// Marking readings of one set entered in error, with a reason.
async function drawMark(flow, at, notices) {
  const title = 'Mark as entered in error';
  flow.element.replaceChildren(heading(title), loading());
  const { value: set, failed } = await ask('chart_vital_set', { patient: flow.patient.id, at });
  if (!flow.isOpen()) return;
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', () => drawMark(flow, at, notices));
    if (shown) flow.show(flow.backLink('Back to vital signs'), heading(title), ...notices, focused(shown));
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
  const reason = el('input', { className: 'sc-field__input', id: `${id}-reason`, name: 'reason', maxLength: 500, required: true, autocomplete: 'off' });
  const reasonError = el('p', { className: 'sc-field__error', id: `${id}-reason-error` });
  reasonError.dataset.for = 'reason';
  reason.setAttribute('aria-describedby', reasonError.id);
  const submit = el('button', { className: 'sc-btn sc-btn--primary', textContent: 'Mark as entered in error' });
  const form = el('form', { className: 'sc-form sc-form--wide' }, formNotice, readings,
    el('div', { className: 'sc-field' }, el('label', { htmlFor: reason.id }, 'Reason ', el('span', { textContent: '(required)' })), reason, reasonError),
    el('p', { className: 'sc-muted', textContent: 'This can\'t be undone.' }),
    el('div', { className: 'sc-actions' }, submit, action('Cancel', () => flow.back())));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const chosen = [...form.querySelectorAll('input[name="chosen"]:checked')].map((box) => box.value);
    const answer = await busy(submit, () => ask('chart_mark_in_error', { patient: flow.patient.id, at, chosen, reason: reason.value }));
    if (!flow.isOpen()) return;
    if (answer.value) {
      flow.changed = true;
      await flow.back([done('Entered in error.')]);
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
      formNotice.replaceChildren(failureNotice(failed, 'Not saved.'));
      return;
    }
    if (failed.kind === 'unknown') flow.changed = true;
    // Not confirmed, or refused: the flowsheet as it is now, with why.
    await flow.back([focused(failureNotice(failed, 'Not saved.'))]);
  });
  flow.show(flow.backLink('Back to vital signs'), heading(title), ...notices,
    el('div', { className: 'sc-formcard sc-formcard--wide' },
      el('p', { className: 'sc-prose' }, 'Set taken ', el('strong', { textContent: when(set.takenAt, set.clinicTimeZone) }), '.'), form));
}
