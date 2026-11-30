// One appointment, a screen of the Schedule view (screens.js), as the web's appointment page shows it
// (Areas/Clinical/Pages/Schedule/Appointment.cshtml): who, when and why, its status, and, while it is still booked and
// the patient is on the clinician's panel, what can happen to it: check the patient in, mark a no-show, reschedule or
// cancel with a reason. The server decides whether it opens and may be changed (the chart's gate), holds each change to
// the page's rules and words, and refuses a change to an appointment someone else changed first; nothing is kept here.
// "Open chart" opens the patient's chart in the Patients view.

import { actions, button, el, notice } from '../dom.js';
import { announced, ask, busy, failureNotice, loading, showFields } from '../admin/common.js';
import { formPrefix, labeled, openPatientChart, plainDate, statusTag, whenFields, whenValues } from './parts.js';

// The appointment open, or being opened: each open has a number of its own, and an answer for any but the current one
// is dropped, never drawn, so nothing of an appointment left behind lands over the one shown or the day.
let current = 0;
// While an open waits for its first answer, another isn't started.
let opening = false;

// Forgets the appointment open: answers still on their way for it are dropped (the view calls this when the person
// moves on, and at sign-out).
export function forgetAppointment() {
  current++;
  opening = false;
}

const isCurrent = (context) => context.token === current;

// Opens appointment `id` of `patient` over the day, unless another is still being opened.
export async function openAppointment(screens, patient, id) {
  if (opening) return;
  opening = true;
  const context = { screens, patient, id, token: ++current };
  try {
    await screens.open('appointment', (screen) => drawAppointment(screen, context, [], true));
  } finally {
    if (isCurrent(context)) opening = false;
  }
}

const title = () => el('h1', { tabIndex: -1, textContent: 'Appointment' });

// Reads the appointment and draws it, with `notices` (what became of a change just sent) under its title. `fresh`: a new
// open, so the screen is emptied first, never showing the appointment before.
async function drawAppointment(screen, context, notices = [], fresh = false) {
  if (fresh || !screen.firstChild) screen.replaceChildren(context.screens.backLink('Back to schedule'), title(), loading());
  const { value: shown, failed } = await ask('schedule_appointment', { patient: context.patient, appointment: context.id });
  if (!isCurrent(context)) return;
  if (failed) {
    // Locked or signed out: the lock or the sign-in takes over, and this open is over.
    if (failed.kind === 'stopped') {
      forgetAppointment();
      screen.replaceChildren();
      context.screens.main();
      return;
    }
    const notice = failureNotice(failed, 'Not shown.', async () => {
      await drawAppointment(screen, context);
      if (isCurrent(context)) screen.querySelector('h1').focus();
    });
    screen.replaceChildren(context.screens.backLink('Back to schedule'), title(), ...notices, notice);
    return;
  }
  render(screen, context, shown, notices);
}

const success = (words) =>
  announced(el('p', { className: 'sc-notice sc-notice--success' }, el('span', { className: 'sc-notice__state', textContent: words })), 'success');

// The banner: who the appointment is for, as the page's banner names them.
function banner(patient) {
  const allergies = patient.allergyStatus === 'listed'
    ? el('ul', { className: 'sc-banner__end' }, ...patient.allergies.map((name) => el('li', { className: 'sc-allergy' }, el('strong', { textContent: name }))))
    : el('span', { className: 'sc-allergy sc-banner__end', textContent: patient.allergyStatus === 'none-known' ? 'No known allergies' : 'Allergies not recorded' });
  if (patient.allergyStatus === 'listed') allergies.setAttribute('aria-label', 'Allergies');
  const section = el('section', { className: 'sc-banner' },
    el('p', { className: 'sc-banner__name', textContent: `${patient.familyName}, ${patient.givenName}` }),
    el('div', { className: 'sc-banner__meta' },
      el('span', {}, 'MRN ', el('span', { className: 'sc-banner__mrn', textContent: patient.mrn })),
      el('span', { textContent: `Born ${plainDate(patient.birthDate)}` })),
    allergies);
  section.setAttribute('aria-label', 'Patient');
  return section;
}

function render(screen, context, shown, notices) {
  const { appointment, patient } = shown;
  const record = el('dl', { className: 'record' },
    el('dt', { textContent: 'When' }), el('dd', { textContent: appointment.when }),
    el('dt', { textContent: 'With' }), el('dd', { textContent: appointment.clinician }),
    el('dt', { textContent: 'Reason' }), el('dd', { textContent: appointment.reason }),
    el('dt', { textContent: 'Status' }), el('dd', {}, statusTag(appointment.status, appointment.statusName)),
    ...(appointment.cancelReason == null ? [] : [el('dt', { textContent: 'Reason for cancelling' }), el('dd', { textContent: appointment.cancelReason })]));
  const panel = el('section', { className: 'sc-panel sc-sheet' }, record);
  panel.setAttribute('aria-label', 'Appointment');
  const panels = [panel];
  if (shown.canChange) panels.push(arrival(screen, context, shown), reschedule(screen, context, shown), cancel(screen, context, shown));
  else if (shown.note) panels.push(el('p', { className: 'sc-muted', textContent: shown.note }));

  const chart = button('Open chart', () => openPatientChart(patient), 'sc-btn sc-btn--compact');
  for (const each of notices) each.dataset.outcome = '';
  // The banner, "Open chart", what a change came to and the panels, a stack apart from one another (docs/brand).
  screen.replaceChildren(context.screens.backLink('Back to schedule'), title(), el('div', { className: 'sc-stack' },
    banner(patient), actions(chart), ...notices, el('div', { className: 'sc-split sc-split--even' }, ...panels)));
}

// Where a form says what its last submit came to.
function formNoticePlace() {
  const place = el('div');
  place.dataset.formNotice = '';
  return place;
}

// A new submit: what the last one came to (the notice under the title, or a form's) is no longer said.
function clearOutcome(screen) {
  for (const each of screen.querySelectorAll('[data-outcome]')) each.remove();
  for (const each of screen.querySelectorAll('[data-form-notice]')) each.replaceChildren();
}

// A change's answer: saved, the appointment as it now is with the page's words; otherwise as the kind of failure asks.
async function changed(screen, context, answer, form, formNotice) {
  // An answer for an appointment the person has left: the change was made or not, there is only nothing to draw.
  if (!isCurrent(context)) return;
  if (answer.value) {
    const done = [success(answer.value.message)];
    // Saved, but no longer open to them (their chart closed meanwhile): the appointment as it now reads to them.
    if (answer.value.appointment) render(screen, context, answer.value.appointment, done);
    else await drawAppointment(screen, context, done);
    if (isCurrent(context)) screen.querySelector('h1')?.focus();
    return;
  }
  const { failed } = answer;
  if (failed.kind === 'stopped') return;
  if (form && failed.kind === 'refused' && Object.keys(failed.fields).length) {
    const rest = showFields(form, failed.fields);
    formNotice.replaceChildren(announced(notice('Not saved.', 'Fix the highlighted fields and try again.', 'danger'), 'danger'),
      ...(rest ? [failureNotice({ ...failed, words: rest }, 'Not saved.')] : []));
    form.querySelector('[aria-invalid="true"]')?.focus();
    return;
  }
  // Never sent: what was typed stays, to send again once a server answers.
  if (failed.kind === 'unreachable') {
    formNotice.replaceChildren(failureNotice(failed, 'Not saved.'));
    formNotice.querySelector('.sc-notice')?.setAttribute('tabindex', '-1');
    formNotice.querySelector('.sc-notice')?.focus();
    return;
  }
  // Refused for a rule (changed by someone else first, off the panel), not confirmed, or a problem: the appointment as
  // it is now, with why, so the person sees whether the change was saved.
  await drawAppointment(screen, context, [failureNotice(failed, 'Not saved.')]);
  if (isCurrent(context)) screen.querySelector('h1')?.focus();
}

let panels = 0;

function titled(words) {
  const id = `appointment-panel-${++panels}`;
  const section = el('section', { className: 'sc-panel sc-sheet' }, el('h2', { className: 'sc-panel__title', id, textContent: words }));
  section.setAttribute('aria-labelledby', id);
  return section;
}

function undoneNote() {
  const id = `appointment-note-${++panels}`;
  return [id, el('p', { className: 'sc-muted', id, textContent: 'This can\'t be undone.' })];
}

function arrival(screen, context, shown) {
  const section = titled('Arrival');
  const formNotice = formNoticePlace();
  const [noteId, note] = undoneNote();
  const version = shown.appointment.version;
  const ids = { patient: context.patient, appointment: context.id, version };
  const checkIn = button('Check in', async () => {
    clearOutcome(screen);
    await changed(screen, context, await busy(checkIn, () => busy(noShow, () => ask('schedule_check_in', ids))), null, formNotice);
  }, 'sc-btn sc-btn--primary');
  const noShow = button('Mark as a no-show', async () => {
    clearOutcome(screen);
    await changed(screen, context, await busy(noShow, () => busy(checkIn, () => ask('schedule_no_show', ids))), null, formNotice);
  });
  for (const each of [checkIn, noShow]) each.setAttribute('aria-describedby', noteId);
  section.append(formNotice, actions(checkIn, noShow), note);
  return section;
}

function reschedule(screen, context, shown) {
  const section = titled('Reschedule');
  const { appointment } = shown;
  const formNotice = formNoticePlace();
  const submit = el('button', { type: 'submit', className: 'sc-btn', textContent: 'Save new time' });
  const form = el('form', { className: 'sc-form', noValidate: true }, formNotice,
    ...whenFields(shown.form, { day: appointment.day, time: appointment.time, minutes: appointment.minutes, reason: appointment.reason }, formPrefix('reschedule')),
    submit);
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    clearOutcome(screen);
    const sent = { patient: context.patient, appointment: context.id, version: appointment.version, ...whenValues(form) };
    await changed(screen, context, await busy(submit, () => ask('schedule_reschedule', sent)), form, formNotice);
  });
  section.append(form);
  return section;
}

function cancel(screen, context, shown) {
  const section = titled('Cancel appointment');
  const formNotice = formNoticePlace();
  const [noteId, note] = undoneNote();
  const reason = el('textarea', { rows: 2, maxLength: shown.form.cancelReasonMaxLength });
  const submit = el('button', { type: 'submit', className: 'sc-btn sc-btn--danger', textContent: 'Cancel appointment' });
  submit.setAttribute('aria-describedby', noteId);
  const form = el('form', { className: 'sc-form', noValidate: true }, formNotice,
    labeled('Reason for cancelling', true, 'cancelReason', reason, formPrefix('cancel')), note, submit);
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    clearOutcome(screen);
    const sent = { patient: context.patient, appointment: context.id, version: shown.appointment.version, cancelReason: reason.value };
    await changed(screen, context, await busy(submit, () => ask('schedule_cancel', sent)), form, formNotice);
  });
  section.append(form);
  return section;
}
