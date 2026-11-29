// The chart's orders, as the web chart's Orders and Results panels show them (Chart.cshtml): the active orders with
// "Change", "Discontinue…" and, for a lab order, "Enter results", the way to the discontinued orders, and the lab
// orders with results in. Registered as two of the chart's actions (patients/actions.js): "Orders", and "New order",
// which opens the order form ("Orders" takes { results: orderId } to open that order's results straight away, as the
// inbox does with openChartAction('orders', { results })); and two with no button, which other screens open: "refill-request" (the inbox, with
// openChartAction('refill-request', { request })) and "order-from-proposal" (the dictation's review, with
// openChartAction('order-from-proposal', { proposal })). The server decides what is offered: change and discontinue only
// for a patient on the clinician's panel while the clinic's server answers (OrdersAnswer.Writable).

import { el } from '../dom.js';
import { registerChartAction } from '../patients/actions.js';
import { focusFirst, heading, link, loading, navigator, read, when, day } from './common.js';
import { orderForm } from './form.js';
import { discontinueOrder, discontinuedOrders } from './discontinue.js';
import { results } from './results.js';
import { refillRequest } from './refill.js';

registerChartAction({
  id: 'orders',
  label: 'Orders',
  // With { results: orderId } (the inbox), that order's results at once, with the orders under them to go back to.
  open: (patient, screen, params) => (params?.results
    ? navigator(patient, screen).under(orders).open(results(params.results))
    : navigator(patient, screen).open(orders)),
});

registerChartAction({
  id: 'new-order',
  label: 'New order',
  // Signed or cancelled, the form goes back to the orders, which say what was done.
  open: (patient, screen) => navigator(patient, screen).under(orders).open(orderForm({})),
});

// An order the clinician's dictation proposed (step 15), from the dictation's review: openChartAction('order-from-proposal',
// { proposal }). Signed, the form goes back to the orders. No button, as for a refill request.
registerChartAction({
  id: 'order-from-proposal',
  label: 'Order from dictation',
  panel: 'requests',
  open: (patient, screen, params) => navigator(patient, screen).under(orders).open(orderForm({ proposal: params?.proposal })),
});

// No panel of the chart's is named "requests", so no button is drawn for it: it opens from another screen.
registerChartAction({
  id: 'refill-request',
  label: 'Refill request',
  panel: 'requests',
  open: (patient, screen, params) => navigator(patient, screen).open(refillRequest(params?.request)),
});

export async function orders(place, nav, notice, mine) {
  const head = heading('Orders');
  const body = el('div', {}, loading());
  place.replaceChildren(nav.backLink(), head, body);
  focusFirst(place, head, notice);
  const answer = await read(nav, mine, body, 'orders_list', { patient: nav.patient.id }, () => nav.reload());
  if (!answer) return;

  const parts = [];
  if (answer.writable) {
    const add = el('button', { type: 'button', className: 'sc-btn sc-btn--compact', textContent: 'New order' });
    add.addEventListener('click', () => nav.open(orderForm({})));
    parts.push(el('p', { className: 'sc-actions' }, add));
  } else if (!answer.onPanel) {
    parts.push(el('p', { className: 'sc-muted', textContent: 'To place an order, add this patient to My patients.' }));
  }

  parts.push(el('h3', { textContent: 'Active orders' }));
  if (answer.active.length === 0) {
    parts.push(el('p', { className: 'sc-muted', textContent: 'No active orders.' }));
  } else {
    parts.push(el('ul', { className: 'sc-list' }, ...answer.active.map((order) => {
      const main = el('span', { className: 'sc-list__main' },
        el('strong', { textContent: order.display }), ` (${order.typeName}) ${order.summary} · signed ${when(order.signedAt)}`);
      const item = el('li', {}, main);
      if (answer.writable) {
        const change = link('Change', () => nav.open(orderForm({ replaces: order.id, kind: order.type })));
        change.setAttribute('aria-label', `Change: ${order.display}`);
        const stop = link('Discontinue…', () => nav.open(discontinueOrder(order)));
        stop.setAttribute('aria-label', `Discontinue…: ${order.display}`);
        const actions = el('span', { className: 'sc-list__actions' }, change, stop);
        if (order.type === 'lab') {
          const enter = link('Enter results', () => nav.open(results(order.id)));
          enter.setAttribute('aria-label', `Enter results: ${order.display}`);
          actions.append(enter);
        }
        item.append(actions);
      }
      return item;
    })));
  }
  parts.push(el('p', {}, link('Discontinued orders', () => nav.open(discontinuedOrders))));

  parts.push(el('h3', { textContent: 'Results' }));
  if (answer.resulted.length === 0) {
    parts.push(el('p', { className: 'sc-muted', textContent: 'No results yet.' }));
  } else {
    parts.push(el('ul', { className: 'sc-list' }, ...answer.resulted.map((resulted) => {
      const open = link(resulted.name, () => nav.open(results(resulted.id)));
      if (resulted.fullName) open.title = resulted.fullName;
      const item = el('li', {}, open);
      item.dataset.resulted = resulted.acknowledged ? 'acknowledged' : 'to-acknowledge';
      if (resulted.abnormal > 0) item.append(' ', el('span', { className: 'sc-tag sc-tag--warning', textContent: 'Abnormal' }));
      if (!resulted.acknowledged) item.append(' ', el('span', { className: 'sc-tag sc-tag--info', textContent: 'To acknowledge' }));
      if (resulted.resultedAt) item.append(' ', el('span', { className: 'sc-muted', textContent: `· ${day(resulted.resultedAt)}` }));
      return item;
    })));
  }
  body.replaceChildren(...parts);
}

orders.backWords = 'Back to orders';
