// A refill request (Refills/Review.cshtml): the medication asked for as the chart has it now, who asked, when and with
// what note, and the two answers: "Approve request…", which opens the order form for it with every check of an order,
// and "Decline request", which needs a message for the patient. Once answered, how, by whom and when. The server says
// whether it can be approved, and why not, in the page's words.

import { el } from '../dom.js';
import { announced, ask, busy, failureNotice, focusFirst, heading, loading, read, showFields, textField, when } from './common.js';
import { orderForm } from './form.js';

export function refillRequest(requestId) {
  const draw = (place, nav, notice, mine) => drawRefill(place, nav, notice, mine, requestId);
  draw.backWords = 'Back to request';
  return draw;
}

async function drawRefill(place, nav, notice, mine, requestId) {
  const head = heading('Refill request');
  const body = el('div', {}, loading());
  place.replaceChildren(nav.backLink(), head, body);
  focusFirst(place, head, notice);
  if (!requestId) {
    body.replaceChildren(failureNotice({ kind: 'problem', words: 'No refill request was named.' }, 'Not shown.'));
    return;
  }
  const refill = await read(nav, mine, body, 'orders_refill', { patient: nav.patient.id, request: requestId }, () => nav.reload());
  if (!refill) return;

  const asked = el('dd', { textContent: refill.medicationDisplay });
  if (refill.sensitive) asked.append(' ', el('span', { className: 'sc-tag sc-tag--warning', textContent: 'Sensitive' }));
  const note = el('dd', {}, refill.note ? el('span', { className: 'sc-note__text', textContent: refill.note }) : el('span', { className: 'sc-muted', textContent: 'None' }));
  const record = el('dl', { className: 'record' },
    el('dt', { textContent: 'Asked for' }), asked,
    el('dt', { textContent: 'On the chart now' }), el('dd', { textContent: refill.onChart }),
    el('dt', { textContent: 'Asked by' }), el('dd', { textContent: `${refill.askedBy}, ${when(refill.requestedAt)}` }),
    el('dt', { textContent: 'Note' }), note);
  const answer = el('div', { className: 'sc-formcard sc-formcard--wide' });
  body.replaceChildren(el('div', { className: 'sc-split sc-split--even' }, el('div', { className: 'sc-sheet' }, record), answer));

  if (refill.state === 'approved') {
    answer.append(el('p', { textContent: `Approved by ${refill.decidedBy}, ${when(refill.decidedAt)}. Ordered ${refill.orderedDisplay}.` }));
    return;
  }
  if (refill.state === 'declined') {
    answer.append(el('p', { textContent: `Declined by ${refill.decidedBy}, ${when(refill.decidedAt)}, with this message to the patient:` }),
      el('p', { className: 'sc-note__text', textContent: refill.declineMessage }));
    return;
  }
  if (!refill.writable) {
    answer.append(el('p', { className: 'sc-muted', textContent: "Answering a refill request needs the clinic's server." }));
    return;
  }
  if (refill.renewable) {
    const approve = el('button', { type: 'button', className: 'sc-btn sc-btn--primary', textContent: 'Approve request…' });
    approve.dataset.refillApprove = '';
    approve.addEventListener('click', () => nav.open(orderForm({ kind: 'medication', refill: refill.id })));
    answer.append(el('p', {}, approve));
  } else {
    answer.append(el('p', { className: 'sc-notice sc-notice--warning' }, el('span', { className: 'sc-notice__state', textContent: "Can't be approved." }), ` ${refill.notRenewable}`));
  }

  const form = el('form', { className: 'sc-form', noValidate: true });
  const message = el('div');
  const field = textField('Message to the patient', 'message', { required: true, multiline: true, maxLength: refill.maxDeclineLength });
  field.querySelector('textarea').rows = 4;
  field.append(el('p', { className: 'sc-muted', textContent: "This can't be undone." }));
  const decline = el('button', { type: 'submit', className: 'sc-btn sc-btn--danger', textContent: 'Decline request' });
  form.append(message, field, el('div', { className: 'sc-actions' }, decline));
  answer.append(form);
  if (!notice) (answer.querySelector('[data-refill-approve]') ?? field.querySelector('textarea')).focus();

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    await busy(decline, async () => {
      const { value, failed } = await ask('orders_decline', { patient: nav.patient.id, request: refill.id, message: form.elements.message.value });
      if (value) {
        await nav.reload({ state: 'Declined.' });
        return;
      }
      if (failed.kind === 'stopped') return;
      const fields = failed.kind === 'refused' ? failed.fields ?? {} : {};
      if (Object.keys(fields).length === 0) {
        // Not confirmed, or answered by someone first: drawn again from the server, with the words.
        await nav.reload(failed);
        return;
      }
      showFields(form, fields);
      const words = announced(el('p', { className: 'sc-notice sc-notice--danger', tabIndex: -1 }, el('span', { className: 'sc-notice__state', textContent: 'Not saved.' }),
        ' Fix the highlighted field and try again.'), 'danger');
      message.replaceChildren(words);
      form.elements.message.focus();
    });
  });
}
