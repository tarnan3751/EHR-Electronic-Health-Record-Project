// The order form (Orders/New.cshtml): a new order, a change (`replaces`: a signed order is never edited, so the form
// opens filled with it and "Sign changed order" signs a new one in its place), or a refill request's approval
// (`refill`: the item fixed, the request beside it). The type is picked by its tab; the item from the type's catalog,
// suggested as the clinician types; then the type's details. "Sign order" sends it all to the server, which holds it to
// the page's rules (OrderSigning): its field messages go beside their fields. When it found a duplicate or something
// against the order, or a note that doesn't stop it, the form asks the server again with the item, and shows what the
// server found, in its words: the duplicate with its reason field, the warnings with the override reason, or the notes,
// after which the next "Sign order" signs. Nothing is worked out here.

import { answerNotice, busy, el, focusAnswer, link, loading } from '../dom.js';
import { focusFirst, heading, read, refusal, textField, when } from './common.js';
import { ask } from '../tauri.js';

// The form for { kind, replaces, refill }, as a screen to open (common.js, navigator).
export function orderForm(options) {
  const draw = (place, nav, notice, mine) => drawForm(place, nav, notice, mine, options);
  return draw;
}

async function drawForm(place, nav, notice, mine, { kind, replaces, refill, proposal }) {
  const head = heading(replaces ? 'Change order' : 'New order');
  const body = el('div', { className: 'sc-formcard sc-formcard--wide sc-tabcard' }, loading());
  place.replaceChildren(nav.pageHead(), head, body);
  focusFirst(head, notice);
  const args = { patient: nav.patient.id, query: { kind: kind ?? null, item: null, replaces: replaces ?? null, refill: refill ?? null, proposal: proposal ?? null } };
  const form = await read(nav, mine, body, 'orders_form', args, () => nav.reload());
  if (!form) return;
  head.textContent = form.replaced ? 'Change order' : 'New order';

  const parts = [];
  if (form.proposed) place.insertBefore(proposedFromDictation(form.proposed), body);
  if (form.types.length > 0) {
    parts.push(el('nav', { ariaLabel: 'Type of order' }, el('ul', { className: 'sc-tabs' }, ...form.types.map((choice) => {
      const tab = link(choice.name, () => nav.replace(orderForm({ kind: choice.type, proposal })));
      if (choice.type === form.type) tab.setAttribute('aria-current', 'page');
      return el('li', {}, tab);
    }))));
  }
  if (!form.type) {
    parts.push(el('p', { className: 'sc-muted', textContent: 'Select an order type.' }));
    body.replaceChildren(...parts);
    return;
  }
  parts.push(orderFields(nav, form));
  body.replaceChildren(...parts);
  // Keyboard first, as the page: the cursor starts in the item, or in a refill's first detail.
  const start = form.itemFixed ? body.querySelector('form [name]:not([name="item"])') : body.querySelector('[name="item"]');
  if (!notice) start?.focus();
}

const typeNames = { lab: 'Lab', imaging: 'Imaging', medication: 'Medication', referral: 'Referral' };

function orderFields(nav, form) {
  const element = el('form', { className: 'sc-form sc-formgrid', noValidate: true });
  element.dataset.orderForm = '';
  const message = el('div');
  element.append(message, el('h3', { textContent: `${typeNames[form.type] ?? form.type} order` }));

  if (form.refill) {
    const refill = form.refill;
    const asked = el('p', {}, el('span', { className: 'sc-notice__state', textContent: 'Refill request.' }), ' ', el('strong', { textContent: refill.medicationDisplay }));
    if (refill.sensitive) asked.append(' ', el('span', { className: 'sc-tag sc-tag--warning', textContent: 'Sensitive' }));
    asked.append(`, requested by ${refill.askedBy}, ${when(refill.requestedAt)}. Signing this order approves the request.`);
    const chart = el('p', { textContent: `On the chart: ${refill.onChart}.` });
    if (refill.note) chart.append(el('br'), "Patient's note: ", el('span', { className: 'sc-note__text', textContent: refill.note }));
    element.append(el('div', { className: 'sc-notice sc-notice--info' }, asked, chart));
  }
  if (form.replaced) {
    const old = form.replaced;
    element.append(el('div', { className: 'sc-notice sc-notice--info' }, el('p', {},
      el('span', { className: 'sc-notice__state', textContent: 'Order being changed.' }), ' ', el('strong', { textContent: old.display }),
      ` ${old.summary} · signed ${when(old.signedAt)}`)));
  }

  // The item, with the type's common items listed, and the rest of the catalog asked for as the clinician types.
  const listId = `order-items-${Math.random().toString(36).slice(2)}`;
  const item = textField('Item', 'item', { required: true, value: form.item ?? '', maxLength: form.maximumLength, readOnly: form.itemFixed, list: form.itemFixed ? undefined : listId });
  const list = el('datalist', { id: listId }, ...form.catalog.map((display) => el('option', { value: display })));
  element.append(item, list);
  for (const detail of form.fields) {
    element.append(textField(detail.label, detail.name, { required: detail.required, value: form.details[detail.name] ?? '', maxLength: form.maximumLength }));
  }

  // What the server found against the item: drawn here when it answers.
  const check = el('div');
  element.append(check);
  if (form.type === 'medication') element.append(disclaimer());
  if (form.replaced) element.append(textField('Reason for the change', 'changeReason', { multiline: true, maxLength: form.maximumReasonLength }));

  const sign = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: form.replaced ? 'Sign changed order' : 'Sign order' });
  sign.dataset.orderSign = '';
  // The answer when only notes that don't stop the order stood in the way: just above "Sign order", so that the next
  // Tab from it is "Sign order".
  const notesAnswer = el('div');
  element.append(notesAnswer, el('div', { className: 'sc-actions' }, sign, link('Cancel', () => nav.back())));

  // Whether the notes that don't stop the order have been shown, for the next "Sign order".
  let seen = false;
  let checkedItem = null;
  const itemInput = item.querySelector('input');
  let typing = 0;
  itemInput.addEventListener('input', () => {
    // Another item: what was found for the last one no longer holds.
    if (checkedItem !== null && itemInput.value.trim().toLowerCase() !== checkedItem) {
      check.replaceChildren();
      notesAnswer.replaceChildren();
      seen = false;
      checkedItem = null;
    }
    const typed = itemInput.value.trim();
    if (form.itemFixed || typed.length < 2) return;
    const mine = ++typing;
    setTimeout(async () => {
      if (mine !== typing) return;
      const { value } = await ask('orders_catalog', { patient: nav.patient.id, kind: form.type, typed });
      if (mine !== typing || !value) return;
      const common = form.catalog.filter((display) => display.toLowerCase().includes(typed.toLowerCase()));
      const all = [...new Set([...common, ...value.items])];
      list.replaceChildren(...all.map((display) => el('option', { value: display })));
    }, 250);
  });

  // What the server found against the item, drawn in `check`; returns it.
  async function showCheck() {
    const { value } = await ask('orders_form', {
      patient: nav.patient.id,
      query: { kind: form.type, item: itemInput.value, replaces: form.replaced?.id ?? null, refill: form.refill?.id ?? null, proposal: form.proposed?.id ?? null },
    });
    if (!value?.check) return null;
    checkedItem = itemInput.value.trim().toLowerCase();
    const kept = Object.fromEntries([...check.querySelectorAll('textarea')].map((area) => [area.name, area.value]));
    check.replaceChildren(...found(value.check, form, kept));
    seen = value.check.warnings.length > 0 && !value.check.stops;
    return value.check;
  }

  element.addEventListener('submit', async (event) => {
    event.preventDefault();
    const values = Object.fromEntries(new FormData(element).entries());
    const details = Object.fromEntries(form.fields.map((detail) => [detail.name, values[detail.name] ?? '']));
    const order = {
      type: form.type, item: values.item ?? '', details, duplicateReason: values.duplicateReason ?? null, safetyReason: values.safetyReason ?? null,
      safetySeen: seen, changeReason: values.changeReason ?? null, replaces: form.replaced?.id ?? null, refill: form.refill?.id ?? null,
      proposal: form.proposed?.id ?? null,
    };
    await busy(sign, async () => {
      const { value, failed } = await ask('orders_sign', { patient: nav.patient.id, order });
      if (value) {
        const done = value.refillApproved
          ? { state: 'Approved.' }
          : { state: value.changed ? 'Order changed.' : 'Order signed.' };
        await nav.back(done);
        return;
      }
      if (failed.kind === 'stopped') return;
      if (failed.kind === 'unknown') {
        // Not confirmed: back to the list, asked of the server again, so the person sees whether it was signed.
        await nav.back(failed);
        return;
      }
      const fieldsGiven = failed.kind === 'refused' && Object.keys(failed.fields ?? {}).length > 0;
      let checked = null;
      if (failed.kind === 'refused' && !failed.fields?.item) {
        // The item is the catalog's: what the server found against it, in its words (a duplicate, a warning, or notes
        // to see first), with the reason fields it asks for.
        checked = await showCheck();
      }
      notesAnswer.replaceChildren();
      if (failed.kind === 'refused' && !fieldsGiven && seen && checked && checked.duplicates.length === 0) {
        // Only notes that don't stop the order, now shown: the answer says so, just above "Sign order", and takes the
        // focus; the next Tab is "Sign order", which signs.
        message.replaceChildren();
        const said = answerNotice('Not signed.', `Check the ${notesWord(checked.warnings)}, then select Sign order again.`, 'warning');
        notesAnswer.append(said);
        focusAnswer(said);
        return;
      }
      refusal(element, message, failed);
    });
  });
  return element;
}

// The duplicates and warnings the server found, as the page draws them, with the reason fields they need. `kept`: what
// was typed in those fields before they were drawn again.
function found(check, form, kept) {
  const parts = [];
  if (check.duplicates.length > 0) {
    const section = el('section', { className: 'sc-notice sc-notice--warning' }, el('h3', { textContent: 'Already ordered' }));
    section.dataset.orderDuplicate = '';
    for (const duplicate of check.duplicates) {
      section.append(el('p', {}, 'An active order for ', el('strong', { textContent: duplicate.display }), ` was signed ${when(duplicate.signedAt)}.`));
    }
    section.append(textField('Reason for duplicate order', 'duplicateReason', { required: true, multiline: true, maxLength: form.maximumReasonLength, value: kept.duplicateReason }));
    parts.push(section);
  }
  if (check.warnings.length > 0) {
    const stops = check.stops;
    const section = el('section', { className: `sc-notice ${stops ? 'sc-notice--danger' : 'sc-notice--warning'}` },
      el('h3', { textContent: stops ? 'Check before signing' : 'Be aware' }));
    section.dataset.orderSafety = stops ? 'reason' : 'information';
    section.append(el('ul', { className: 'sc-list' }, ...check.warnings.map((warning) => {
      const item = el('li', {}, el('strong', { textContent: warning.heading }), ' ',
        el('span', { className: 'sc-tag sc-tag--warning', textContent: warning.severity }), el('br'), warning.advice);
      item.dataset.safety = warning.kind;
      if (warning.detail) item.append(el('br'), warning.detail);
      item.append(el('br'), el('span', { className: 'sc-muted', textContent: warning.source }));
      return item;
    })));
    if (stops) {
      section.append(textField('Override reason', 'safetyReason', { required: true, multiline: true, maxLength: form.maximumReasonLength, value: kept.safetyReason }));
    } else {
      section.append(el('p', { textContent: "These don't stop the order." }));
    }
    parts.push(section);
  }
  return parts;
}

// What the notes that don't stop the order are, for the answer that asks the clinician to check them: interactions, or
// warnings of any other kind (a medication in the same class as an allergy).
function notesWord(warnings) {
  const interactions = warnings.every((warning) => warning.kind === 'interaction');
  if (interactions) return warnings.length === 1 ? 'interaction' : 'interactions';
  return warnings.length === 1 ? 'warning' : 'warnings';
}

// The order the dictation proposed (Notes/_ProposedFromDictation.cshtml): the clinician's words as heard, marked in what
// they said around them, with what was heard after them and the review's checks. Nothing in the form is filled in
// from it.
function proposedFromDictation(proposed) {
  const section = el('section', { className: 'sc-notice sc-notice--warning' },
    el('p', {}, el('span', { className: 'sc-notice__state', textContent: 'Proposed from dictation.' }), ' Nothing is filled in from it. One order only.'),
    el('p', { className: 'sc-proposal__value' }, el('span', { className: 'sc-proposal__field', textContent: 'As heard:' }), ` ${proposed.before}`,
      el('mark', { className: 'sc-transcript__source', textContent: proposed.words }), proposed.after));
  section.dataset.proposedFromDictation = proposed.id;
  if (proposed.heardAfter) {
    section.append(el('p', { className: 'sc-proposal__value' }, el('span', { className: 'sc-proposal__field', textContent: 'Heard after it:' }), ` ${proposed.heardAfter}`));
  }
  for (const words of proposed.checks) section.append(el('p', { className: 'sc-proposal__warning', textContent: words }));
  section.append(el('p', { textContent: `Dictated ${when(proposed.dictatedAt)}.` }));
  return section;
}

// That the checks are not a complete reference, beside a medication's form, as the page says it.
function disclaimer() {
  const element = el('div', { className: 'sc-muted' },
    el('p', { textContent: 'Demonstration decision support, not a complete clinical reference.' }),
    el('details', {}, el('summary', { textContent: 'More about what is checked' }), el('ul', {},
      el('li', { textContent: "A medication order is checked against the patient's allergies and medications." }),
      el('li', { textContent: "Allergies and medications without a code aren't checked." }),
      el('li', { textContent: "No warning doesn't mean a combination is safe." }))));
  element.dataset.safetyDisclaimer = '';
  return element;
}
