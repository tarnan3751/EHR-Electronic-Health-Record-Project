// An emergency access's review, a screen of the Audit and Inbox views (screens.js), as the web's review page shows it
// (Areas/Clinical/Pages/Admin/EmergencyAccess.cshtml): who used it, the patient by ID, when, the reason given and what
// was done under it, then the review, or its form once the access has ended, for an administrator who isn't its
// clinician. The server holds a review to the page's rules and says why when it refuses; nothing is kept here.

import { actions, el, notice } from '../dom.js';
import { announced, ask, busy, cell, dash, failureNotice, showFields, table, utc } from './common.js';

const outcomes = [['appropriate', 'Appropriate'], ['not-appropriate', 'Not appropriate']];

// Opens the review of access `id` over the screen shown, with "Back to …" in `backWords`.
export function openReview(screens, id, backWords) {
  return screens.open('review', (screen) => drawReview(screen, { id, screens, backWords }));
}

const title = (...tags) => el('h1', { tabIndex: -1 }, 'Break-the-glass access ', ...tags);

// Reads the access and draws it, with `notices` (what became of a review just sent) under its title.
async function drawReview(screen, context, notices = []) {
  const { value: access, failed } = await ask('admin_emergency_access', { id: context.id });
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', async () => {
      await drawReview(screen, context);
      screen.querySelector('h1').focus();
    });
    if (shown) screen.replaceChildren(context.screens.backLink(context.backWords), title(), ...notices, shown);
    return;
  }
  render(screen, context, access, notices);
}

const utcTime = (at) => el('dd', { className: 'sc-table__mono', textContent: `${utc(at)} UTC` });

function render(screen, context, access, notices) {
  const { review } = access;
  const head = [
    context.screens.backLink(context.backWords),
    title(review ? el('span', { className: 'sc-tag', textContent: 'Reviewed' }) : el('span', { className: 'sc-tag sc-tag--danger', textContent: 'Review' })),
  ];
  // Said at the top, with the time, so nobody looks for the form while the access lasts.
  if (!review && !access.ended) head.push(notice(`In force until ${utc(access.expiresAt)} UTC.`, 'Review it once it ends.', 'info'));

  const record = el('dl', { className: 'record sc-panel' },
    el('dt', { textContent: 'Clinician' }), el('dd', { textContent: access.clinician }),
    el('dt', { textContent: 'Patient ID' }), el('dd', { className: 'sc-table__id', textContent: access.patientId }),
    el('dt', { textContent: 'Began' }), utcTime(access.grantedAt),
    el('dt', { textContent: access.ended ? 'Ended' : 'Ends' }), utcTime(access.expiresAt),
    el('dt', { textContent: 'Reason given' }), el('dd', {}, el('span', { className: 'sc-note__text', textContent: access.reason })));

  const done = el('div', { className: 'sc-access__done' }, record, el('h2', { textContent: 'What they did' }));
  if (!access.events.length) done.append(el('p', { className: 'sc-empty', textContent: 'No events.' }));
  else {
    const events = table('', [['When (UTC)', 'sc-table__fit'], ['Action', 'sc-table__fit'], ['Part', 'sc-table__fit'], ['Record'], ['Site', 'sc-table__fit']],
      access.events.map((event) => el('tr', {},
        cell('sc-table__mono', utc(event.occurredAt)),
        cell('', event.actionName),
        event.part ? cell('sc-table__mono', event.part) : dash(),
        event.table ? cell('sc-table__id', `${event.table} ${event.rowId ?? ''}`.trim()) : dash(),
        cell('', event.site))));
    events.querySelector('table').dataset.accessEvents = '';
    done.append(events);
    // The audit log has them all, by this clinician, patient and dates (its filters).
    if (access.moreEvents) done.append(el('p', { className: 'sc-muted', textContent: `Showing the first ${access.events.length}. See them all in the audit log.` }));
  }

  screen.replaceChildren(...head, ...notices, el('div', { className: 'sc-access' }, done, reviewPanel(screen, context, access)));
}

function reviewPanel(screen, context, access) {
  const panel = el('section', { className: 'sc-panel sc-access__review' }, el('h2', { className: 'sc-panel__title', textContent: 'Review' }));
  const { review } = access;
  if (review) {
    const tone = review.outcome === 'not-appropriate' ? 'sc-tag--danger' : 'sc-tag--success';
    panel.append(
      el('p', {}, el('span', { className: `sc-tag ${tone}`, textContent: review.outcomeName }), ` Reviewed by ${review.reviewer}, `,
        el('span', { className: 'sc-table__mono', textContent: `${utc(review.reviewedAt)} UTC` }), '.'),
      el('p', { className: 'sc-note__text', textContent: review.note }),
    );
  } else if (!access.ended) {
    panel.append(el('p', { className: 'sc-muted', textContent: 'Available once the access ends.' }));
  } else if (access.own) {
    panel.append(notice('Your own access.', 'Another administrator reviews it.', 'info'));
  } else if (access.notNow) {
    panel.append(el('p', { className: 'sc-muted', textContent: access.notNow }));
  } else {
    panel.append(reviewForm(screen, context));
  }
  return panel;
}

// Keyboard first, as on the page: the first choice, then the note, then "Mark reviewed". Each form's ids are its own:
// the Audit and Inbox views may each hold one.
let forms = 0;

function reviewForm(screen, context) {
  const id = `review-${++forms}`;
  const outcomeError = el('p', { className: 'sc-field__error', id: `${id}-outcome-error` });
  outcomeError.dataset.for = 'outcome';
  const choices = el('fieldset', { className: 'sc-field' }, el('legend', { className: 'sc-field__label', textContent: 'Was it appropriate?' }),
    ...outcomes.map(([value, name]) => el('label', { className: 'sc-check' }, el('input', { type: 'radio', name: 'outcome', value }), ` ${name}`)),
    outcomeError);
  choices.setAttribute('aria-describedby', `${id}-outcome-error`);
  const note = el('textarea', { className: 'sc-field__input', id: `${id}-note`, name: 'note', rows: 4, maxLength: 500, required: true });
  note.setAttribute('aria-describedby', `${id}-note-error`);
  const noteError = el('p', { className: 'sc-field__error', id: `${id}-note-error` });
  noteError.dataset.for = 'note';
  const submit = el('button', { className: 'sc-btn sc-btn--primary', textContent: 'Mark reviewed' });
  submit.setAttribute('aria-describedby', `${id}-done-note`);
  const formNotice = el('div');
  const form = el('form', { className: 'sc-form' }, formNotice, choices,
    el('div', { className: 'sc-field' }, el('label', { className: 'sc-field__label', htmlFor: `${id}-note`, textContent: 'Note' }), note, noteError),
    el('p', { className: 'sc-muted', id: `${id}-done-note`, textContent: 'This can\'t be undone.' }), actions(submit));

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const outcome = form.elements.outcome.value || null;
    const answer = await busy(submit, () => ask('admin_review', { id: context.id, outcome, note: note.value }));
    if (answer.value) {
      render(screen, context, answer.value, [announced(el('p', { className: 'sc-notice sc-notice--success' }, el('span', { className: 'sc-notice__state', textContent: 'Reviewed.' })), 'success')]);
      screen.querySelector('h1').focus();
      return;
    }
    const { failed } = answer;
    if (failed.kind === 'stopped') return;
    if (failed.kind === 'refused' && Object.keys(failed.fields).length) {
      const rest = showFields(form, failed.fields);
      formNotice.replaceChildren(...(rest ? [failureNotice({ ...failed, words: rest }, 'Not saved.')] : []));
      (form.querySelector('[aria-invalid="true"]') ?? (failed.fields.outcome ? form.elements.outcome[0] : note)).focus();
      return;
    }
    // Nothing happened: the form stays as typed, to send again once a server answers.
    if (failed.kind === 'unreachable') {
      formNotice.replaceChildren(failureNotice(failed, 'Not saved.'));
      return;
    }
    // Refused for a rule (reviewed first, still in force, the reviewer's own), not confirmed, or a problem: the access
    // as it is now, with why, so the person sees whether a review was saved.
    await drawReview(screen, context, [failureNotice(failed, 'Not saved.')]);
    screen.querySelector('h1').focus();
  });
  return form;
}
