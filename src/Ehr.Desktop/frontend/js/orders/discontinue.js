// Discontinuing an active order (Orders/Discontinue.cshtml), with its required reason, and the patient's discontinued
// orders (Orders/Discontinued.cshtml), newest first. The server holds the reason to the page's rule
// (ClinicalOrders.DiscontinueReasonProblem) and says when the order is no longer active.

import { el } from '../dom.js';
import { announced, ask, busy, failureNotice, focusFirst, heading, link, loading, read, showFields, textField, when } from './common.js';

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
    place.replaceChildren(nav.backLink(), head, form);
    focusFirst(place, head, notice);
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
        const fields = failed.kind === 'refused' ? failed.fields ?? {} : {};
        const elsewhere = showFields(form, fields);
        const words = Object.keys(fields).length > 0
          ? announced(el('p', { className: 'sc-notice sc-notice--danger', tabIndex: -1 }, el('span', { className: 'sc-notice__state', textContent: 'Not saved.' }),
            ` ${elsewhere || 'Fix the highlighted field and try again.'}`), 'danger')
          : failureNotice(failed, 'Not saved.');
        if (words) words.tabIndex = -1;
        message.replaceChildren(...(words ? [words] : []));
        (form.querySelector('[aria-invalid="true"]') ?? words)?.focus();
      });
    });
  };
}

export async function discontinuedOrders(place, nav, notice, mine) {
  const head = heading('Discontinued orders');
  const body = el('div', {}, loading());
  place.replaceChildren(nav.backLink(), head, body);
  focusFirst(place, head, notice);
  const answer = await read(nav, mine, body, 'orders_discontinued', { patient: nav.patient.id }, () => nav.reload());
  if (!answer) return;
  if (answer.orders.length === 0) {
    body.replaceChildren(el('p', { className: 'sc-empty', textContent: 'No discontinued orders.' }));
    return;
  }
  const th = (text, className = '') => el('th', { scope: 'col', className, textContent: text });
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
  body.replaceChildren(el('div', { className: 'sc-table-wrap' }, el('table', { className: 'sc-table' },
    el('thead', {}, el('tr', {}, th('Order'), th('Signed', 'sc-table__fit'), th('Discontinued', 'sc-table__fit'), th('By'), th('Reason'))),
    el('tbody', {}, ...rows))));
  if (answer.more) body.append(el('p', { className: 'sc-muted', textContent: `Latest ${answer.limit} discontinued orders.` }));
}
discontinuedOrders.backWords = 'Back to discontinued orders';
