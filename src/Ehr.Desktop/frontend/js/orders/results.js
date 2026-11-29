// An order's results (Orders/Results.cshtml): the tests with their values, flagged when outside the reference range
// and listed first, with the range; "Acknowledge results", which can't be undone; and, while the order still takes
// results, entering the values the lab reported. Every flag, range and unit is the server's (ResultsAnswer), and so is
// every place on the trends' charts: they are drawn here as the page draws them (_Trend.cshtml, sc-trend), in SVG.

import { busy, el, empty, loading, muted, notice as standing, table, trendFigure } from '../dom.js';
import { clockInput } from '../schedule/parts.js';
import { ask, focusFirst, heading, read, refusal, sheet, textField, when } from './common.js';

export function results(orderId) {
  const draw = (place, nav, notice, mine) => drawResults(place, nav, notice, mine, orderId);
  draw.backWords = 'Back to results';
  return draw;
}

async function drawResults(place, nav, notice, mine, orderId) {
  const head = heading('Results');
  // The screen's parts a stack apart (docs/brand: sc-stack), the trends and the acknowledgment included.
  const body = el('div', { className: 'sc-stack' }, loading());
  place.replaceChildren(nav.pageHead(), head, body);
  focusFirst(place, head, notice);
  const order = await read(nav, mine, body, 'orders_results', { patient: nav.patient.id, order: orderId }, () => nav.reload());
  if (!order) return;
  head.textContent = `Results: ${order.display}`;

  const parts = [muted(`Ordered by ${order.signedBy}, ${when(order.signedAt)}.`)];
  const filed = order.filed;
  if (filed.length === 0) {
    parts.push(empty(order.status === 'revoked' ? 'Order discontinued. No results.' : 'No results.'));
  } else {
    if (order.abnormal > 0) {
      const words = `${order.abnormal} of ${filed.length} ${filed.length === 1 ? 'result' : 'results'} ${order.abnormal === 1 ? 'is' : 'are'} outside the reference range.`;
      parts.push(standing('Abnormal.', words, 'warning'));
    }
    parts.push(table('', [['Test'], ['Result', 'sc-table__fit'], ['Flag', 'sc-table__fit'], ['Reference range', 'sc-table__fit'], ['Collected', 'sc-table__fit']],
      filed.map((test) => {
        const name = el('th', { scope: 'row', textContent: test.name });
        if (test.fullName) name.title = test.fullName;
        const row = el('tr', { className: test.flag ? 'sc-table__flagged' : '' }, name,
          el('td', { className: 'sc-table__mono', textContent: test.value }),
          el('td', {}, ...(test.flag ? [el('span', { className: 'sc-tag sc-tag--warning', textContent: test.flag })] : [])),
          el('td', { className: 'sc-table__mono', textContent: test.range }),
          el('td', { className: 'sc-table__mono', textContent: when(test.collectedAt) }));
        row.dataset.result = test.flag ? 'abnormal' : 'normal';
        return row;
      })));
    if (order.trends?.length) {
      // Each test's values over time, this result with the patient's earlier ones (step 9).
      parts.push(el('h3', { textContent: 'Trends' }), el('div', { className: 'sc-trends' }, ...order.trends.map(trend)));
    }
    parts.push(acknowledgment(nav, order));
  }
  if (order.openToResults && (order.canEnter || !order.onPanel)) parts.push(entry(nav, order, filed.length));
  // A lab test with no result fields has nothing to enter, as the web's page says.
  else if (order.openToResults && filed.length === 0 && order.waiting.length === 0) parts.push(muted('No result fields set up for this test.'));
  body.replaceChildren(...parts);
}

function acknowledgment(nav, order) {
  const part = sheet('Acknowledgment');
  if (order.acknowledgedAt) {
    part.append(el('p', { textContent: `Acknowledged by ${order.acknowledgedBy}, ${when(order.acknowledgedAt)}.` }));
  } else if (order.canAcknowledge) {
    const button = el('button', { type: 'button', className: 'sc-btn sc-btn--primary', textContent: 'Acknowledge results' });
    button.dataset.acknowledge = '';
    button.addEventListener('click', () => busy(button, async () => {
      const { value, failed } = await ask('orders_acknowledge', { patient: nav.patient.id, order: order.orderId, seen: order.seen });
      if (failed?.kind === 'stopped') return;
      // Done, or not: drawn again from the server, saying which.
      await nav.reload(value ? { state: 'Results acknowledged.' } : failed);
    }));
    part.append(muted("This can't be undone."), button);
  } else if (!order.onPanel) {
    part.append(muted('Not acknowledged. To acknowledge results, add this patient to My patients.'));
  } else {
    part.append(muted('Not acknowledged.'));
  }
  return part;
}

function entry(nav, order, filedCount) {
  const part = sheet(filedCount === 0 ? 'Enter results' : 'Enter the remaining results');
  if (order.labConnected) part.append(standing('Lab connected.', "Enter results only if the lab can't send them.", 'info'));
  if (!order.onPanel) {
    part.append(muted('To enter results, add this patient to My patients.'));
    return part;
  }
  const form = el('form', { className: 'sc-form', noValidate: true });
  const message = el('div');
  form.append(message, muted("Leave a test empty if its result hasn't come in."));
  for (const test of order.waiting) {
    const field = textField(`${test.name} ${test.hint}`, test.code, {});
    const input = field.querySelector('input');
    input.inputMode = 'decimal';
    if (test.fullName) field.querySelector('label').title = test.fullName;
    form.append(field);
  }
  // When the sample was collected, on the clinic's 24-hour clock: the day, and the time typed as it is written
  // ("14:30"), sent together as the page's one field ("2026-11-15T14:30"), whose message goes under the time.
  const [defaultDay = '', defaultTime = ''] = (order.collectedDefault ?? '').split('T');
  const collectedDay = textField('Day collected', 'collectedDay', { required: true, type: 'date', value: defaultDay });
  const collectedTime = clockInput(`Time collected (${order.clockName})`, 'collectedAt', defaultTime, `orders-collected-${order.orderId}`);
  const file = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'File results' });
  file.dataset.fileResults = '';
  form.append(collectedDay, collectedTime, el('div', { className: 'sc-actions' }, file));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const values = Object.fromEntries(order.waiting.map((test) => [test.code, form.elements.namedItem(test.code).value]).filter(([, value]) => value.trim() !== ''));
    await busy(file, async () => {
      const { value, failed } = await ask('orders_file_results', {
        patient: nav.patient.id, order: order.orderId, values, collectedAt: collectedAt(form),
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
      refusal(form, message, failed);
    });
  });
  part.append(form);
  return part;
}

// The day and time typed, as the server takes them: "2026-11-15T14:30"; the time alone, or nothing, when there's no
// day, so that the server's message says what is missing.
function collectedAt(form) {
  const shownDay = form.elements.namedItem('collectedDay').value.trim();
  const time = form.elements.namedItem('collectedAt').value.trim();
  return shownDay && time ? `${shownDay}T${time}` : '';
}

// One test's values over time (_Trend.cshtml): the chart, with the range as a band behind the line and values outside it
// as diamonds, the sentence that says what it shows, and every value in a table, so the chart is never the only way.
const trend = (shown) => trendFigure({
  code: shown.code, title: shown.title, unit: shown.unit, summary: shown.summary, note: shown.note, clockName: shown.clockName,
  chart: { width: shown.width, height: shown.height, band: shown.band, line: shown.line, points: shown.points },
  rows: shown.rows.map((row) => [row.taken, row.value]),
});
