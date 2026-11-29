// The forms that change a signed note, each over the note it is about (notes.js), with the web page's words: Add
// addendum, marking sensitive or unmarking (the note, an addendum or a visit summary), Write visit summary and
// Withdraw visit summary. Each sends its one request through the Rust side (notes.rs) and goes back to the note, asked
// of the server again, saying what was done. A refusal is shown above the form, with each field's messages beside it;
// a write that wasn't confirmed goes back to the note with the warning, so the clinician sees whether it was applied.
// Imports only what is after it in main.js's list.

import { ask } from '../admin/common.js';
import { clinicTime } from '../time.js';
import { actions, asAnswer, busy, el, failureNotice, field, focusAnswer, link, muted, notice, showFields, title } from '../dom.js';

const heading = (text) => title(2, text);
const prose = (...content) => el('p', { className: 'sc-prose' }, ...content);
const more = (summary, items) => el('details', {}, el('summary', { textContent: summary }), el('ul', {}, ...items.map((text) => el('li', { textContent: text }))));

let hints = 0;

// A "Sensitive" tick with its hint, "Views are logged."
function sensitiveTick() {
  const id = `notes-sensitive-hint-${++hints}`;
  const input = el('input', { type: 'checkbox', name: 'sensitive' });
  input.setAttribute('aria-describedby', id);
  return { input, parts: [el('label', { className: 'sc-check' }, input, ' Sensitive'), el('p', { className: 'sc-field__hint', id, textContent: 'Views are logged.' })] };
}

// A form card: the notice place, then the fields, then the button and Cancel, a quiet link. `send` makes the request from
// the form's values; `state` is the word a refusal starts with ("Not signed."); `danger`: the button is the danger one,
// which names a destructive action ("Withdraw visit summary").
function formCard(nav, { fields, words, button: label, state, send, danger = false }) {
  const form = el('form', { className: 'sc-form sc-form--wide', noValidate: true });
  const place = el('div');
  const submit = el('button', { type: 'submit', className: danger ? 'sc-btn sc-btn--danger' : 'sc-btn sc-btn--primary', textContent: label });
  form.append(place, ...fields, ...words, actions(submit, link('Cancel', () => nav.back())));
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    void busy(submit, async () => {
      const done = await send();
      // Done, or perhaps done: the form is never left filled and enabled to be sent again (an addendum is permanent).
      if (done.value || done.failed.kind === 'unknown') {
        // Written, or perhaps: the chart is asked again when the person goes back to it (notes.js, nav.wrote).
        nav.wrote = true;
        for (const control of form.elements) control.disabled = true;
        form.inert = true;
      }
      if (done.value) return nav.back({ done: done.value.done, showSensitive: done.value.showSensitive });
      if (done.failed.kind === 'unknown') return nav.back({ warning: failureNotice(done.failed, state) });
      const unplaced = showFields(form, done.failed.fields ?? {});
      const shown = done.failed.kind === 'refused'
        ? failureNotice({ ...done.failed, words: unplaced || (Object.keys(done.failed.fields ?? {}).length ? 'Fix the highlighted fields and try again.' : done.failed.words) }, state)
        : failureNotice(done.failed, state);
      // Mistakes in the fields: the cursor in the first to fix, the notice announced. Anything else: the notice is the
      // answer, with the focus.
      const fix = form.querySelector('[aria-invalid="true"]');
      place.replaceChildren((fix ? shown : asAnswer(shown)) ?? '');
      if (fix) fix.focus();
      else focusAnswer(place);
    });
  });
  return el('div', { className: 'sc-formcard sc-formcard--wide' }, form);
}

function textArea(rows, maxLength) {
  const area = el('textarea', { className: 'sc-field__input', rows, maxLength, required: true });
  return area;
}

function reasonInput(maxLength) {
  return el('input', { className: 'sc-field__input', maxLength, required: true, autocomplete: 'off' });
}

// Add addendum: the text and, for a note that isn't sensitive, "Sensitive".
export function addendumForm(nav, view) {
  return async (holder) => {
    const text = textArea(8, 16000);
    const tick = sensitiveTick();
    holder.append(nav.backLink('Back to note'), heading('Add addendum'), formCard(nav, {
      fields: [field('Addendum', 'text', text, { required: true })],
      words: [...(view.note.sensitive ? [muted('Sensitive, as the note is.')] : tick.parts), muted("This can't be undone.")],
      button: 'Sign addendum',
      state: 'Not signed.',
      send: () => ask('notes_add_addendum', { patient: nav.patient.id, noteId: view.note.id, text: text.value, sensitive: !view.note.sensitive && tick.input.checked }),
    }));
  };
}

// Mark sensitive or unmark: the note itself, an addendum or a visit summary, with a reason; the Sensitivity page's words.
export function sensitivityForm(nav, view, { kind, item }) {
  return async (holder) => {
    const at = (moment) => clinicTime(moment, view.clinicTimeZone);
    const target = kind === 'note' ? view.note : item;
    const sensitive = target.sensitive;
    const what = kind === 'addendum' ? 'addendum' : kind === 'summary' ? 'visit summary' : 'note';
    const title = sensitive ? `Unmark this ${what} as sensitive` : `Mark this ${what} sensitive`;
    holder.append(nav.backLink('Back to note'), heading(title));
    const card = el('div', { className: 'sc-formcard sc-formcard--wide' });
    card.append(kind === 'addendum'
      ? prose('Addendum by ', el('strong', { textContent: item.author }), `, signed ${at(item.signedAt)}.`)
      : kind === 'summary'
        ? prose('Visit summary released by ', el('strong', { textContent: item.releasedBy }), `, ${at(item.releasedAt)}.`)
        : prose(`Note signed ${at(view.note.signedAt)}.`));
    if (!sensitive) card.append(prose('Views are logged.'));
    let items;
    if (kind === 'summary' && !sensitive) {
      items = ['Hidden on the note\'s page until someone shows sensitive items.', 'In the portal, the patient sees it when they choose to.',
        'Proxies see it only if the patient allows sensitive items.', 'Only you or the note\'s signer can unmark it.'];
    } else if (kind === 'summary') {
      items = ['Shown with the note again, and in the portal to the patient\'s proxies.'];
    } else if (!sensitive) {
      items = ['Hidden from the chart until someone shows sensitive items.',
        kind === 'note' ? 'Its addenda and visit summaries become sensitive too.' : 'The note\'s visit summaries become sensitive too.',
        'Not kept offline.', kind === 'note' && view.note.isSigner ? 'Only you can unmark it.' : 'Only you or the note\'s signer can unmark it.'];
    } else if (kind === 'note') {
      items = ['Addenda sensitive only because of this note are unmarked too.', 'Its visit summaries are unmarked too, unless an addendum is still sensitive.',
        'An addendum marked on its own stays marked.'];
    } else {
      items = ['The note\'s visit summaries are unmarked too, unless the note or another addendum is still sensitive.'];
    }
    card.append(more(sensitive ? 'More about unmarking' : 'More about sensitive items', items));
    const heldByNote = (kind === 'addendum' && view.note.sensitive) || (kind === 'summary' && view.sourcesSensitive);
    if (sensitive && heldByNote && kind === 'summary') {
      card.append(notice("Can't unmark yet.", 'Unmark the note and its sensitive addenda first.', 'info'));
    } else if (sensitive && heldByNote) {
      card.append(notice("Can't unmark yet.", 'Unmark the note first.', 'info'));
    } else if (sensitive && !target.mayUnmark) {
      card.append(notice("Can't unmark.", 'Only the person who marked it or the note\'s signer can.', 'info'));
    } else {
      const reason = reasonInput(500);
      const form = formCard(nav, {
        fields: [field('Reason', 'reason', reason, { required: true })],
        words: [],
        button: sensitive ? 'Unmark as sensitive' : 'Mark sensitive',
        state: 'Not saved.',
        send: () => ask('notes_change_sensitivity', {
          patient: nav.patient.id, noteId: view.note.id, mark: !sensitive, reason: reason.value,
          addendum: kind === 'addendum' ? item.id : null, summary: kind === 'summary' ? item.id : null,
        }),
      });
      card.append(form.firstChild);
    }
    holder.append(card);
  };
}

// Write visit summary: the three parts and "Sensitive", unless the note or an addendum is sensitive, when it is too.
export function summaryForm(nav, view) {
  return async (holder) => {
    // Each label says the patient reads it (docs/brand: "Reason (shown to the patient)").
    const parts = [['What we talked about (shown to the patient)', 'talkedAbout'], ['What we found (shown to the patient)', 'found'],
      ['What happens next (shown to the patient)', 'nextSteps']]
      .map(([label, name]) => ({ name, area: textArea(5, 4000), label }));
    const tick = sensitiveTick();
    holder.append(nav.backLink('Back to note'), heading('Write visit summary'));
    if (view.sourcesSensitive) holder.append(notice('Sensitive summary.', 'Proxies see it only if the patient allows sensitive items.', 'info'));
    holder.append(formCard(nav, {
      fields: parts.map((part) => field(part.label, part.name, part.area, { required: true })),
      words: [...(view.sourcesSensitive ? [] : tick.parts), muted("This can't be undone."),
        more('More about visit summaries', ['Proxies see it too; a sensitive one only if the patient allows sensitive items.',
          'Leave out codes and record numbers.', 'To correct a released summary, withdraw it and write a new one.'])],
      button: 'Release visit summary',
      state: 'Not released.',
      send: () => ask('notes_release_summary', {
        patient: nav.patient.id, noteId: view.note.id, talkedAbout: parts[0].area.value, found: parts[1].area.value, nextSteps: parts[2].area.value,
        sensitive: !view.sourcesSensitive && tick.input.checked,
      }),
    }));
  };
}

// Withdraw visit summary, with a reason.
export function withdrawForm(nav, view, summary) {
  return async (holder) => {
    const reason = reasonInput(500);
    holder.append(nav.backLink('Back to note'), heading('Withdraw visit summary'),
      prose('Released by ', el('strong', { textContent: summary.releasedBy }), `, ${clinicTime(summary.releasedAt, view.clinicTimeZone)}.`),
      formCard(nav, {
        fields: [field('Reason', 'reason', reason, { required: true })],
        words: [muted('The patient and proxies will no longer see it in the portal.'),
          more('More about withdrawing', ['The portal says a summary from that date was withdrawn by the care team.',
            'It stays on the note, struck through, with your reason.', 'If the patient viewed it, they\'re emailed that there\'s something new, with no details.'])],
        button: 'Withdraw visit summary',
        danger: true,
        state: 'Not withdrawn.',
        send: () => ask('notes_withdraw_summary', { patient: nav.patient.id, noteId: view.note.id, summaryId: summary.id, reason: reason.value }),
      }));
  };
}
