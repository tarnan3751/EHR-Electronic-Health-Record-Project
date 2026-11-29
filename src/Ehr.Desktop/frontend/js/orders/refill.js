// A refill request (Refills/Review.cshtml): the medication asked for as the chart has it now, who asked, when and with
// what note, and the two answers: "Approve request…", which opens the order form for it with every check of an order,
// and "Decline request", which needs a message for the patient. Once answered, how, by whom and when. The server says
// whether it can be approved, and why not, in the page's words. Opened from the inbox, its way back to the inbox sits
// beside the chart's (common.js, navigator).

import { busy, el, loading, muted, notice as standing } from '../dom.js';
import { focusFirst, heading, read, refusal, textField, when } from './common.js';
import { ask } from '../tauri.js';
import { orderForm } from './form.js';

export function refillRequest(requestId) {
  const draw = (place, nav, notice, mine) => drawRefill(place, nav, notice, mine, requestId);
  draw.backWords = 'Back to request';
  return draw;
}

async function drawRefill(place, nav, notice, mine, requestId) {
  const head = heading('Refill request');
  const body = el('div', {}, loading());
  place.replaceChildren(nav.pageHead(), head, body);
  focusFirst(head, notice);
  if (!requestId) {
    body.replaceChildren(standing('Not shown.', 'Refill request not found.', 'danger'));
    return;
  }
  const refill = await read(nav, mine, body, 'orders_refill', { patient: nav.patient.id, request: requestId }, () => nav.reload());
  if (!refill) return;

  const asked = el('dd', { textContent: refill.medicationDisplay });
  if (refill.sensitive) asked.append(' ', el('span', { className: 'sc-tag sc-tag--warning', textContent: 'Sensitive' }));
  const note = el('dd', {}, refill.note ? el('span', { className: 'sc-note__text', textContent: refill.note }) : muted('None'));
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
    answer.append(muted("Answering a refill request needs the clinic's server."));
    return;
  }
  if (refill.renewable) {
    const approve = el('button', { type: 'button', className: 'sc-btn sc-btn--primary', textContent: 'Approve request…' });
    approve.dataset.refillApprove = '';
    approve.addEventListener('click', () => nav.open(orderForm({ kind: 'medication', refill: refill.id })));
    answer.append(el('p', {}, approve));
  } else {
    answer.append(standing("Can't be approved.", refill.notRenewable, 'warning'));
  }

  const form = el('form', { className: 'sc-form', noValidate: true });
  const message = el('div');
  const field = textField('Message to the patient', 'message', { required: true, multiline: true, maxLength: refill.maxDeclineLength });
  field.querySelector('textarea').rows = 4;
  field.append(muted("This can't be undone."));
  const decline = el('button', { type: 'submit', className: 'sc-btn sc-btn--danger', textContent: 'Decline request' });
  // The decline's own answer sits with it, beside "Decline request", never directly under "Approve request…", where it
  // would read as the approval's.
  form.append(field, message, el('div', { className: 'sc-actions' }, decline));
  // The focus stays where focusFirst put it, on the heading (or the notice), as on every other screen.
  answer.append(form);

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
      refusal(form, message, failed, 'Fix the highlighted field and try again.');
    });
  });
}
