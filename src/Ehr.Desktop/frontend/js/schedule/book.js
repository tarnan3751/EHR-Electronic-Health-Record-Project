// "Book appointment", an action of a chart in the Patients view (patients/actions.js), as the web's booking page offers
// it (Areas/Clinical/Pages/Schedule/New.cshtml): with which clinician, when (the clinic's clock), for how long and why.
// The server opens the form only for a patient on the clinician's panel and holds a booking to the page's rules and
// words, refusing a time the clinician is already booked for; nothing is kept here. main.js imports this once, which
// registers the action. What a booking came to is one notice, which takes the focus (dom.js answerNotice); a form sent
// back with mistakes puts the cursor in the first field to fix instead.

import { actions, answerNotice, asAnswer, busy, el, failureNotice, focusAnswer, link, loading, showFields, title as heading } from '../dom.js';
import { registerChartAction } from '../patients/actions.js';
import { ask } from '../admin/common.js';
import { confirmed, formPrefix, isUnconfirmed, labeled, markUnconfirmed, whenFields, whenValues } from './parts.js';
import { openScheduleDay } from './view.js';

// After a booking for this patient that wasn't confirmed, beside a time the server says is already booked.
const MAY_BE_SAVED = "The earlier booking wasn't confirmed. Check the schedule before booking again.";

const title = () => heading(2, 'Book appointment');

async function open(patient, screen) {
  screen.element.replaceChildren(screen.backLink(), title(), loading());
  screen.element.querySelector('h2').focus();
  const { value: form, failed } = await ask('schedule_booking_form', { patient: patient.id });
  if (!screen.isOpen()) return;
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', async () => {
      await open(patient, screen);
    });
    if (shown) {
      // Drawn again, the heading that had the focus is gone: the new one takes it.
      screen.element.replaceChildren(screen.backLink(), title(), shown);
      screen.element.querySelector('h2').focus();
    }
    return;
  }
  draw(patient, screen, form);
  // The heading drawn again takes the focus the loading one had.
  screen.element.querySelector('h2').focus();
}

function draw(patient, screen, offered, notices = []) {
  const prefix = formPrefix('book');
  const formNotice = el('div', {}, ...notices);
  const clinician = el('select', {}, ...offered.clinicians.map((each) =>
    el('option', { value: each.id, textContent: each.name, selected: each.id === offered.clinician })));
  const submit = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'Book appointment' });
  const form = el('form', { className: 'sc-form sc-formcard sc-formcard--wide sc-formgrid', noValidate: true }, formNotice,
    labeled('Clinician', true, 'clinician', clinician, prefix),
    ...whenFields(offered.form, { day: offered.day, minutes: offered.minutes }, prefix),
    actions(submit, link('Cancel', () => screen.close())));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const sent = { patient: patient.id, clinician: clinician.value || null, ...whenValues(form) };
    const answer = await busy(submit, () => ask('schedule_book', sent));
    if (!screen.isOpen()) return;
    if (answer.value) {
      confirmed(patient.id);
      // Booked: the form again, for the next, with the words for this one, which take the focus.
      draw(patient, screen, offered, [answerNotice(answer.value.message, '', 'success')]);
      if (!focusAnswer(screen.element)) screen.element.querySelector('h2').focus();
      return;
    }
    const { failed } = answer;
    if (failed.kind === 'stopped') return;
    if (failed.kind === 'refused' && Object.keys(failed.fields).length) {
      // A time already booked, after a booking for this patient that wasn't confirmed, may be that booking.
      const fields = { ...failed.fields };
      if (fields.time && isUnconfirmed(patient.id)) fields.time = [...fields.time, MAY_BE_SAVED];
      // One notice: the fields' messages beside them, any with no place on the form in it, and the cursor in the first.
      const rest = showFields(form, fields);
      formNotice.replaceChildren(answerNotice('Not saved.', rest || 'Fix the highlighted fields and try again.', 'danger'));
      form.querySelector('[aria-invalid="true"]')?.focus();
      return;
    }
    // Not confirmed: never sent again; the Schedule view shows that clinician's day, which lists it if it was booked,
    // with the place to check named.
    if (failed.kind === 'unknown') {
      markUnconfirmed(patient.id);
      openScheduleDay(sent.clinician, sent.day, answerNotice('Not confirmed.', 'Check the schedule before booking again.', 'warning'));
      return;
    }
    // Never sent, refused for a rule (off the panel), or a problem: what was typed stays, with why.
    showFields(form, {});
    formNotice.replaceChildren(...[asAnswer(failureNotice(failed, 'Not saved.'))].filter(Boolean));
    focusAnswer(formNotice);
  });
  screen.element.replaceChildren(screen.backLink(), title(), form);
}

registerChartAction({ id: 'book-appointment', label: 'Book appointment', open, needsPanel: true });
