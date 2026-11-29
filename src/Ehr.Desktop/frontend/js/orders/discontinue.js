// Discontinuing an active order (Orders/Discontinue.cshtml), with its required reason, and the patient's discontinued
// orders (Orders/Discontinued.cshtml), newest first. The server holds the reason to the page's rule
// (ClinicalOrders.DiscontinueReasonProblem) and says when the order is no longer active.

import { busy, el, empty, link, loading, muted, table } from '../dom.js';
import { focusFirst, heading, read, refusal, textField, when } from './common.js';
import { ask } from '../tauri.js';

const typeNames = { lab: 'Lab', imaging: 'Imaging', medication: 'Medication', referral: 'Referral' };

// The screen for one active order, as the orders list gave it.
export function discontinueOrder(order) {
  return (place, nav, notice) => {
    const head = heading('Discontinue order');
    const form = el('form', { className: 'sc-form sc-formcard', noValidate: true });
    const message = el('div');
    const reason = textField('Reason for discontinuing', 'reason', { required: true, multiline: true, maxLength: 500 });
    reason.querySelector('textarea').rows = 3;
    const stop = el('button', { type: 'submit', className: 'sc-btn sc-btn--danger', textContent: 'Discontinue order' });
    form.append(message, el('h3', { textContent: `${typeNames[order.type] ?? order.typeName} order` }),
      el('p', {}, el('strong', { textContent: order.display }), ` ${order.summary} · signed ${when(order.signedAt)}`),
      reason, el('div', { className: 'sc-actions' }, stop, link('Cancel', () => nav.back())));
    place.replaceChildren(nav.pageHead(), head, form);
    focusFirst(head, notice);
    if (!notice) reason.querySelector('textarea').focus();

    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      await busy(stop, async () => {
        const { value, failed } = await ask('orders_discontinue', { patient: nav.patient.id, order: order.id, reason: form.elements.reason.value });
        if (value) {
          await nav.back({ state: 'Order discontinued.' });
          return;
        }
        if (failed.kind === 'stopped') return;
        if (failed.kind === 'unknown') {
          await nav.back(failed);
          return;
        }
        refusal(form, message, failed, 'Fix the highlighted field and try again.');
      });
    });
  };
}

export async function discontinuedOrders(place, nav, notice, mine) {
  const head = heading('Discontinued orders');
  const body = el('div', {}, loading());
  place.replaceChildren(nav.pageHead(), head, body);
  focusFirst(head, notice);
  const answer = await read(nav, mine, body, 'orders_discontinued', { patient: nav.patient.id }, () => nav.reload());
  if (!answer) return;
  if (answer.orders.length === 0) {
    body.replaceChildren(empty('No discontinued orders.'));
    return;
  }
  const rows = answer.orders.map((order) => {
    const reason = el('td', {});
    if (order.changed) reason.append(el('span', { className: 'sc-tag', textContent: 'Changed' }), ' ');
    reason.append(order.reason);
    return el('tr', {},
      el('td', {}, el('strong', { textContent: order.display }), ` (${order.typeName})`, el('br'), order.summary),
      el('td', { className: 'sc-table__mono', textContent: when(order.signedAt) }),
      el('td', { className: 'sc-table__mono', textContent: when(order.discontinuedAt) }),
      el('td', { textContent: order.discontinuedBy }),
      reason);
  });
  body.replaceChildren(table('', [['Order'], ['Signed', 'sc-table__fit'], ['Discontinued', 'sc-table__fit'], ['By'], ['Reason']], rows));
  if (answer.more) body.append(muted(`Latest ${answer.limit} discontinued orders.`));
}
discontinuedOrders.backWords = 'Back to discontinued orders';
