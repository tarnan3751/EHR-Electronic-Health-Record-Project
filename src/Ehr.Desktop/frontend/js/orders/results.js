// An order's results (Orders/Results.cshtml): the tests with their values, flagged when outside the reference range
// and listed first, with the range; "Acknowledge results", which can't be undone; and, while the order still takes
// results, entering the values the lab reported. Every flag, range and unit is the server's (ResultsAnswer), and so is
// every place on the trends' charts: they are drawn here as the page draws them (_Trend.cshtml, sc-trend), in SVG.

import { el } from '../dom.js';
import { announced, ask, busy, failureNotice, focusFirst, heading, loading, read, showFields, textField, when } from './common.js';

export function results(orderId) {
  const draw = (place, nav, notice, mine) => drawResults(place, nav, notice, mine, orderId);
  draw.backWords = 'Back to results';
  return draw;
}

async function drawResults(place, nav, notice, mine, orderId) {
  const head = heading('Results');
  const body = el('div', {}, loading());
  place.replaceChildren(nav.backLink(), head, body);
  focusFirst(place, head, notice);
  const order = await read(nav, mine, body, 'orders_results', { patient: nav.patient.id, order: orderId }, () => nav.reload());
  if (!order) return;
  head.textContent = `Results: ${order.display}`;

  const parts = [el('p', { className: 'sc-muted', textContent: `Ordered by ${order.signedBy}, ${when(order.signedAt)}.` })];
  const filed = order.filed;
  if (filed.length === 0) {
    parts.push(el('p', { className: 'sc-empty', textContent: order.status === 'revoked' ? 'Order discontinued. No results.' : 'No results yet.' }));
  } else {
    if (order.abnormal > 0) {
      const words = `${order.abnormal} of ${filed.length} ${filed.length === 1 ? 'result' : 'results'} ${order.abnormal === 1 ? 'is' : 'are'} outside the reference range.`;
      parts.push(el('p', { className: 'sc-notice sc-notice--warning' }, el('span', { className: 'sc-notice__state', textContent: 'Abnormal.' }), ` ${words}`));
    }
    const th = (text, className = '') => el('th', { scope: 'col', className, textContent: text });
    parts.push(el('div', { className: 'sc-table-wrap' }, el('table', { className: 'sc-table' },
      el('thead', {}, el('tr', {}, th('Test'), th('Result', 'sc-table__fit'), th('Flag', 'sc-table__fit'), th('Reference range', 'sc-table__fit'), th('Collected', 'sc-table__fit'))),
      el('tbody', {}, ...filed.map((test) => {
        const name = el('th', { scope: 'row', textContent: test.name });
        if (test.fullName) name.title = test.fullName;
        const row = el('tr', { className: test.flag ? 'sc-table__flagged' : '' }, name,
          el('td', { className: 'sc-table__mono', textContent: test.value }),
          el('td', {}, ...(test.flag ? [el('span', { className: 'sc-tag sc-tag--warning', textContent: test.flag })] : [])),
          el('td', { className: 'sc-table__mono', textContent: test.range }),
          el('td', { className: 'sc-table__mono', textContent: when(test.collectedAt) }));
        row.dataset.result = test.flag ? 'abnormal' : 'normal';
        return row;
      })))));
    if (order.trends?.length) {
      // Each test's values over time, this result with the patient's earlier ones (step 9).
      parts.push(el('h3', { textContent: 'Trends' }), el('div', { className: 'sc-trends' }, ...order.trends.map(trendFigure)));
    }
    parts.push(acknowledgment(nav, order));
  }
  if (order.openToResults && (order.canEnter || !order.onPanel)) parts.push(entry(nav, order, filed.length));
  body.replaceChildren(...parts);
}

function acknowledgment(nav, order) {
  const sheet = el('div', { className: 'sc-sheet' }, el('h3', { textContent: 'Acknowledgment' }));
  if (order.acknowledgedAt) {
    sheet.append(el('p', { textContent: `Acknowledged by ${order.acknowledgedBy}, ${when(order.acknowledgedAt)}.` }));
  } else if (order.canAcknowledge) {
    const button = el('button', { type: 'button', className: 'sc-btn sc-btn--primary', textContent: 'Acknowledge results' });
    button.dataset.acknowledge = '';
    button.addEventListener('click', () => busy(button, async () => {
      const { value, failed } = await ask('orders_acknowledge', { patient: nav.patient.id, order: order.orderId, seen: order.seen });
      if (failed?.kind === 'stopped') return;
      // Done, or not: drawn again from the server, saying which.
      await nav.reload(value ? { state: 'Results acknowledged.' } : failed);
    }));
    sheet.append(el('p', { className: 'sc-muted', textContent: "This can't be undone." }), button);
  } else if (!order.onPanel) {
    sheet.append(el('p', { className: 'sc-muted', textContent: 'Not acknowledged. To acknowledge results, add this patient to My patients.' }));
  } else {
    sheet.append(el('p', { className: 'sc-muted', textContent: 'Not acknowledged.' }));
  }
  return sheet;
}

function entry(nav, order, filedCount) {
  const sheet = el('div', { className: 'sc-sheet' }, el('h3', { textContent: filedCount === 0 ? 'Enter results' : 'Enter the remaining results' }));
  if (order.labConnected) {
    sheet.append(el('p', { className: 'sc-notice sc-notice--info' }, el('span', { className: 'sc-notice__state', textContent: 'Lab connected.' }),
      " Enter results only if the lab can't send them."));
  }
  if (!order.onPanel) {
    sheet.append(el('p', { className: 'sc-muted', textContent: 'To enter results, add this patient to My patients.' }));
    return sheet;
  }
  const form = el('form', { className: 'sc-form', noValidate: true });
  const message = el('div');
  form.append(message, el('p', { className: 'sc-muted', textContent: "Leave a test empty if its result hasn't come in." }));
  for (const test of order.waiting) {
    const field = textField(`${test.name} ${test.hint}`, test.code, {});
    const input = field.querySelector('input');
    input.inputMode = 'decimal';
    if (test.fullName) field.querySelector('label').title = test.fullName;
    form.append(field);
  }
  const collected = textField(`Sample collected (${order.clockName})`, 'collectedAt', { required: true, type: 'datetime-local', value: order.collectedDefault });
  const file = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'File results' });
  file.dataset.fileResults = '';
  form.append(collected, el('div', { className: 'sc-actions' }, file));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const values = Object.fromEntries(order.waiting.map((test) => [test.code, form.elements[test.code].value]).filter(([, value]) => value.trim() !== ''));
    await busy(file, async () => {
      const { value, failed } = await ask('orders_file_results', {
        patient: nav.patient.id, order: order.orderId, values, collectedAt: form.elements.collectedAt.value,
      });
      if (value) {
        await nav.reload({ state: 'Results filed.' });
        return;
      }
      if (failed.kind === 'stopped') return;
      const fields = failed.kind === 'refused' ? failed.fields ?? {} : {};
      if (failed.kind === 'unknown' || (failed.kind === 'refused' && Object.keys(fields).length === 0)) {
        // Not confirmed, or the order changed since: drawn again from the server, with the words.
        await nav.reload(failed);
        return;
      }
      const elsewhere = showFields(form, fields);
      const words = Object.keys(fields).length > 0
        ? announced(el('p', { className: 'sc-notice sc-notice--danger', tabIndex: -1 }, el('span', { className: 'sc-notice__state', textContent: 'Not saved.' }),
          ` ${elsewhere || 'Fix the highlighted fields and try again.'}`), 'danger')
        : failureNotice(failed, 'Not saved.');
      if (words) words.tabIndex = -1;
      message.replaceChildren(...(words ? [words] : []));
      (form.querySelector('[aria-invalid="true"]') ?? words)?.focus();
    });
  });
  sheet.append(form);
  return sheet;
}

// One test's values over time (_Trend.cshtml): the chart, with the range as a band behind the line and values outside it
// as diamonds, the sentence that says what it shows, and every value in a table, so the chart is never the only way.
const SVG = 'http://www.w3.org/2000/svg';

function svg(tag, attributes) {
  const element = document.createElementNS(SVG, tag);
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, String(value));
  return element;
}

function trendFigure(trend) {
  const chart = svg('svg', {
    class: 'sc-trend__chart', viewBox: `0 0 ${trend.width} ${trend.height}`, role: 'img', focusable: 'false',
    'aria-label': `Chart of ${trend.title.toLowerCase()}, described under it`,
  });
  if (trend.band) chart.append(svg('rect', { class: 'sc-trend__range', x: 0, y: trend.band.y, width: trend.width, height: trend.band.height }));
  chart.append(svg('polyline', { class: 'sc-trend__line', points: trend.line }));
  for (const point of trend.points) {
    const [x, y] = [Number(point.x), Number(point.y)];
    chart.append(point.outside
      ? svg('rect', { class: 'sc-trend__point sc-trend__point--outside', x: x - 4, y: y - 4, width: 8, height: 8, transform: `rotate(45 ${point.x} ${point.y})` })
      : svg('circle', { class: 'sc-trend__point', cx: point.x, cy: point.y, r: 3.5 }));
  }
  const summary = el('p', { className: 'sc-trend__summary', textContent: trend.summary });
  if (trend.note) summary.append(el('span', { className: 'sc-visually-hidden', textContent: ` ${trend.note}` }));
  const rows = trend.rows.map((row) => el('tr', {}, el('td', { className: 'sc-table__mono', textContent: row.taken }), el('td', { className: 'sc-table__mono', textContent: row.value })));
  const figure = el('figure', { className: 'sc-trend' }, el('figcaption', { className: 'sc-trend__title', textContent: trend.unit ? `${trend.title} (${trend.unit})` : trend.title }), chart, summary,
    el('details', { className: 'sc-trend__values' }, el('summary', { textContent: 'The values as a table' }), el('div', { className: 'sc-table-wrap' },
      el('table', { className: 'sc-table' }, el('thead', {}, el('tr', {}, el('th', { scope: 'col', textContent: `Taken (${trend.clockName})` }), el('th', { scope: 'col', textContent: 'Value' }))),
        el('tbody', {}, ...rows)))));
  figure.dataset.trend = trend.code;
  return figure;
}
