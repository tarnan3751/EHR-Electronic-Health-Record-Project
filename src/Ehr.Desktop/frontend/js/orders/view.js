// The chart's orders, as the web chart's Orders and Results panels show them (Chart.cshtml): the active orders with
// "Change", "Discontinue…" and, for a lab order, "Enter results", the way to the discontinued orders, and the lab
// orders with results in. Registered as two of the chart's actions (patients/actions.js): "Orders", and "New order",
// which opens the order form ("Orders" takes { results: orderId } to open that order's results straight away, as the
// inbox does with openChartAction('orders', { results, inbox })); and two with no button, which other screens open:
// "refill-request" (the inbox, with openChartAction('refill-request', { request, inbox })) and "order-from-proposal"
// (the dictation's review, with openChartAction('order-from-proposal', { proposal })). `inbox`, from the inbox, is the
// way back to it, beside the chart's. The server decides what is offered: change and discontinue only for a patient on
// the clinician's panel while the clinic's server answers (OrdersAnswer.Writable).

import { el, link, loading, muted } from '../dom.js';
import { registerChartAction } from '../patients/actions.js';
import { day, focusFirst, heading, navigator, read, sheet, when } from './common.js';
import { orderForm } from './form.js';
import { discontinueOrder, discontinuedOrders } from './discontinue.js';
import { results } from './results.js';
import { refillRequest } from './refill.js';

registerChartAction({
  id: 'orders',
  label: 'Orders',
  // With { results: orderId }, that order's results at once: from the inbox, with the chart and the inbox to go back
  // to, as the web's results page has; otherwise with the orders under them.
  open: (patient, screen, params) => {
    if (!params?.results) return navigator(patient, screen).open(orders);
    if (params.inbox) return navigator(patient, screen, { inbox: params.inbox }).open(results(params.results));
    return navigator(patient, screen).under(orders).open(results(params.results));
  },
});

registerChartAction({
  id: 'new-order',
  label: 'New order',
  needsPanel: true,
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
  open: (patient, screen, params) => navigator(patient, screen, { inbox: params?.inbox }).open(refillRequest(params?.request)),
});

// The orders, as the chart's Orders and Results panels: "New order" on the line above the title, then the active orders
// and the results, each a panel (sc-sheet).
export async function orders(place, nav, notice, mine) {
  const head = heading('Orders');
  const body = el('div', {}, loading());
  place.replaceChildren(nav.pageHead(), head, body);
  focusFirst(place, head, notice);
  const answer = await read(nav, mine, body, 'orders_list', { patient: nav.patient.id }, () => nav.reload());
  if (!answer) return;

  if (answer.writable) {
    // What opens a screen is a link, drawn as a compact button (docs/brand).
    place.firstChild.replaceWith(nav.pageHead(link('New order', () => nav.open(orderForm({})), 'sc-btn sc-btn--compact')));
  }
  const parts = [];
  if (!answer.writable && !answer.onPanel) parts.push(muted('To place an order, add this patient to My patients.'));

  const active = answer.active.length === 0 ? muted('No active orders.') : el('ul', { className: 'sc-list' }, ...answer.active.map((order) => {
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
  }));
  parts.push(sheet('Active orders', active, el('p', {}, link('Discontinued orders', () => nav.open(discontinuedOrders)))));

  const resulted = answer.resulted.length === 0 ? muted('No results.') : el('ul', { className: 'sc-list' }, ...answer.resulted.map((each) => {
    const open = link(each.name, () => nav.open(results(each.id)));
    if (each.fullName) open.title = each.fullName;
    const item = el('li', {}, open);
    item.dataset.resulted = each.acknowledged ? 'acknowledged' : 'to-acknowledge';
    if (each.abnormal > 0) item.append(' ', el('span', { className: 'sc-tag sc-tag--warning', textContent: 'Abnormal' }));
    if (!each.acknowledged) item.append(' ', el('span', { className: 'sc-tag sc-tag--info', textContent: 'To acknowledge' }));
    if (each.resultedAt) item.append(' ', el('span', { className: 'sc-muted', textContent: `· ${day(each.resultedAt)}` }));
    return item;
  }));
  parts.push(sheet('Results', resulted));
  body.replaceChildren(...parts);
}

orders.backWords = 'Back to orders';
