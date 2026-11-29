// An emergency access's review, a screen of the Audit and Inbox views (screens.js), as the web's review page shows it
// (Areas/Clinical/Pages/Admin/EmergencyAccess.cshtml): who used it, the patient by ID, when, the reason given and what
// was done under it, then the review, or its form once the access has ended, for an administrator who isn't its
// clinician. Times in UTC, labeled "UTC", as the audit log's are. The server holds a review to the page's rules and
// says why when it refuses; nothing is kept here.

import {
  actions, answerNotice, asAnswer, busy, cell, dash, el, empty, failureNotice, field, focusAnswer, muted, notice, showFields,
  table, tag, title,
} from '../dom.js';
import { utcTime } from '../time.js';
import { ask } from '../tauri.js';

const outcomes = [['appropriate', 'Appropriate'], ['not-appropriate', 'Not appropriate']];

// A part of the record as the audit's filter and columns name it, in words: "visit-note" is "Visit note".
export function partName(part) {
  if (part === 'fhir') return 'FHIR';
  const words = String(part).replaceAll('-', ' ');
  return words.charAt(0).toUpperCase() + words.slice(1);
}

// Opens the review of access `id` over the screen shown, with "Back to …" in `backWords`.
export function openReview(screens, id, backWords) {
  return screens.open('review', (screen) => drawReview(screen, { id, screens, backWords }));
}

// The screen's title, with the access's review state as a tag once it's known.
const heading = (...tags) => title(1, 'Break-the-glass access', ...tags);
const utc = (at) => `${utcTime(at)} UTC`;

// Reads the access and draws it, with `notices` (what became of a review just sent) under its title.
async function drawReview(screen, context, notices = []) {
  const { value: access, failed } = await ask('admin_emergency_access', { id: context.id });
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', async () => {
      await drawReview(screen, context);
      screen.querySelector('h1').focus();
    });
    if (shown) screen.replaceChildren(context.screens.backLink(context.backWords), heading(), ...notices, shown);
    return;
  }
  render(screen, context, access, notices);
}

const utcValue = (at) => el('dd', { className: 'sc-table__mono', textContent: utc(at) });

function render(screen, context, access, notices) {
  const { review } = access;
  const head = [context.screens.backLink(context.backWords), heading(review ? tag('Reviewed') : tag('Needs review', 'danger'))];
  // Said at the top, with the time, so nobody looks for the form while the access lasts.
  if (!review && !access.ended) head.push(notice(`In force until ${utc(access.expiresAt)}.`, 'Review it once it ends.', 'info'));

  const record = el('dl', { className: 'record sc-panel' },
    el('dt', { textContent: 'Clinician' }), el('dd', { textContent: access.clinician }),
    el('dt', { textContent: 'Patient ID' }), el('dd', { className: 'sc-table__id', textContent: access.patientId }),
    el('dt', { textContent: 'Began' }), utcValue(access.grantedAt),
    el('dt', { textContent: access.ended ? 'Ended' : 'Ends' }), utcValue(access.expiresAt),
    el('dt', { textContent: 'Reason given' }), el('dd', {}, el('span', { className: 'sc-note__text', textContent: access.reason })));

  const done = el('div', { className: 'sc-access__done' }, record, el('h2', { textContent: 'What they did' }));
  if (!access.events.length) done.append(empty('No events.'));
  else {
    const events = table('', [['When (UTC)', 'sc-table__fit'], ['Action', 'sc-table__fit'], ['Part', 'sc-table__fit'], ['Record'], ['Site', 'sc-table__fit']],
      access.events.map((event) => el('tr', {},
        cell('sc-table__mono', utcTime(event.occurredAt)),
        cell('', event.actionName),
        event.part ? cell('', partName(event.part)) : dash(),
        event.table ? cell('sc-table__id', `${event.table} ${event.rowId ?? ''}`.trim()) : dash(),
        cell('', event.site))));
    events.querySelector('table').dataset.accessEvents = '';
    done.append(events);
    // The audit log has them all, by this clinician, patient and dates (its filters).
    if (access.moreEvents) done.append(muted(`Showing the first ${access.events.length}. See them all in the audit log.`));
  }

  screen.replaceChildren(...head, ...notices, el('div', { className: 'sc-access' }, done, reviewPanel(screen, context, access)));
}

function reviewPanel(screen, context, access) {
  const panel = el('section', { className: 'sc-panel sc-access__review' }, el('h2', { className: 'sc-panel__title', textContent: 'Review' }));
  const { review } = access;
  if (review) {
    const tone = review.outcome === 'not-appropriate' ? 'danger' : 'success';
    panel.append(
      el('p', {}, tag(review.outcomeName, tone), ` Reviewed by ${review.reviewer}, `,
        el('span', { className: 'sc-table__mono', textContent: utc(review.reviewedAt) }), '.'),
      el('p', { className: 'sc-note__text', textContent: review.note }),
    );
  } else if (!access.ended) {
    panel.append(muted('Available once the access ends.'));
  } else if (access.own) {
    panel.append(notice('Your own access.', 'Another administrator reviews it.', 'info'));
  } else if (access.notNow) {
    panel.append(muted(access.notNow));
  } else {
    panel.append(reviewForm(screen, context));
  }
  return panel;
}

// The review's rules, the page's (EmergencyAccessReviews.Check, on the note as typed less its outer spaces), checked
// before asking, by field: the server holds them too.
function check(outcome, note) {
  const fields = {};
  if (!outcome) fields.outcome = ['Select whether it was appropriate.'];
  const text = note.trim();
  if (!text) fields.note = ['Note is required.'];
  else if (text.length < 10 || text.length > 500) fields.note = ['Note must be 10 to 500 characters.'];
  return fields;
}

// Keyboard first, as on the page: the first choice, then the note, then "Mark reviewed". Each form's ids are its own:
// the Audit and Inbox views may each hold one.
let forms = 0;

function reviewForm(screen, context) {
  const id = `review-${++forms}`;
  const radios = outcomes.map(([value]) => el('input', { type: 'radio', name: 'outcome', value, required: true }));
  const outcomeError = el('p', { className: 'sc-field__error', id: `${id}-outcome-error` });
  outcomeError.dataset.for = 'outcome';
  const legend = el('legend', { className: 'sc-field__label' }, 'Was it appropriate? ', el('span', { textContent: '(required)' }));
  const choices = el('fieldset', { className: 'sc-field' }, legend,
    ...outcomes.map(([, name], index) => el('label', { className: 'sc-check' }, radios[index], ` ${name}`)), outcomeError);
  choices.setAttribute('aria-describedby', outcomeError.id);
  const note = el('textarea', { rows: 4, maxLength: 500 });
  const submit = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'Mark reviewed' });
  submit.setAttribute('aria-describedby', `${id}-done-note`);
  const formNotice = el('div', { hidden: true });
  // Shows `shown` at the form's top, or nothing (and no gap) without it.
  const formSays = (shown) => {
    formNotice.replaceChildren(shown);
    formNotice.hidden = false;
  };
  // The consequence beside the button it belongs to.
  const form = el('form', { className: 'sc-form', noValidate: true }, formNotice, choices,
    field('Note', 'note', note, { required: true, id: `${id}-note` }),
    actions(submit, el('span', { className: 'sc-muted', id: `${id}-done-note`, textContent: 'This can\'t be undone.' })));

  // A form that comes back with mistakes: each beside its field (the outcome's on its group, which showFields can't mark
  // as one control), the notice above, and the cursor in the first field to fix.
  const refuse = (fields) => {
    const rest = showFields(form, fields);
    for (const radio of radios) {
      if (fields.outcome) radio.setAttribute('aria-invalid', 'true');
      else radio.removeAttribute('aria-invalid');
    }
    formSays(notice('Not saved.', rest || 'Fix the highlighted fields and try again.', 'danger'));
    (fields.outcome ? radios[0] : note).focus();
  };

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const outcome = radios.find((radio) => radio.checked)?.value ?? null;
    const mistakes = check(outcome, note.value);
    if (Object.keys(mistakes).length) {
      refuse(mistakes);
      return;
    }
    const answer = await busy(submit, () => ask('admin_review', { id: context.id, outcome, note: note.value }));
    if (answer.value) {
      render(screen, context, answer.value, [answerNotice('Reviewed.')]);
      focusAnswer(screen);
      return;
    }
    const { failed } = answer;
    if (failed.kind === 'stopped') return;
    if (failed.kind === 'refused' && Object.keys(failed.fields ?? {}).length) {
      refuse(failed.fields);
      return;
    }
    // Nothing happened: the form stays as typed, to send again once a server answers.
    if (failed.kind === 'unreachable') {
      formSays(asAnswer(failureNotice(failed, 'Not saved.')));
      focusAnswer(formNotice);
      return;
    }
    // Refused for a rule (reviewed first, still in force, the reviewer's own), not confirmed, or a problem: the access
    // as it is now, with why, so the person sees whether a review was saved.
    await drawReview(screen, context, [asAnswer(failureNotice(failed, 'Not saved.'))]);
    if (!focusAnswer(screen)) screen.querySelector('h1').focus();
  });
  return form;
}
