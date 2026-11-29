// One appointment, a screen of the Schedule view, as the web's (Areas/Clinical/Pages/Schedule/Appointment.cshtml). The
// server decides whether it opens and may be changed, and refuses a change to one someone else changed first; nothing
// is kept here. What a change came to is one focused notice: under the title once it is drawn again, or in the form
// when what was typed stays to be sent again.

import { actions, answerNotice, asAnswer, backLink, busy, button, el, failureNotice, focusAnswer, link, loading, muted, patientBanner, refuseFields } from '../dom.js';
import { ask } from '../tauri.js';
import { bannerPatient, formPrefix, labeled, openPatientChart, statusTag, whenFields, whenValues } from './parts.js';

// The appointment open: each open has a number, and an answer for any but the current one is dropped.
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

// The way back from a chart "Open chart" opened: the Schedule view on the day it showed, with this appointment over it
// again. view.js gives it (setReturnToAppointment), as this module can't import it.
let returnTo = async () => {};

export function setReturnToAppointment(fn) {
  returnTo = fn;
}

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

// The line above the title: the way back to the day, and once the patient is named, "Open chart".
function head(context, patient = null) {
  const line = el('p', {}, backLink('Back to schedule', () => context.screens.back()));
  if (patient) {
    line.append(' · ', link('Open chart', () => openPatientChart(patient,
      { words: 'Back to appointment', go: () => returnTo(context.patient, context.id) })));
  }
  return el('div', { className: 'sc-pagehead' }, line);
}

// Reads the appointment and draws it, `notices` under its title. `fresh`: emptied first.
async function drawAppointment(screen, context, notices = [], fresh = false) {
  if (fresh || !screen.firstChild) screen.replaceChildren(head(context), title(), loading());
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
    screen.replaceChildren(head(context), title(), ...notices, ...(notice ? [notice] : []));
    return;
  }
  render(screen, context, shown, notices);
}

// Draws `notices` again with the appointment as it now is, then focuses the answer among them, or the title.
async function answered(screen, context, notices, drawn = null) {
  if (drawn) render(screen, context, drawn, notices);
  else await drawAppointment(screen, context, notices);
  if (isCurrent(context) && !focusAnswer(screen)) screen.querySelector('h1')?.focus();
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
  if (shown.canChange) {
    // Check in on the appointment's day, a no-show once its start has passed: neither yet, or any more, and the arrival
    // part isn't drawn, as on the web's page.
    if (shown.canCheckIn || shown.canNoShow) panels.push(arrival(screen, context, shown));
    panels.push(reschedule(screen, context, shown), cancel(screen, context, shown));
  } else if (shown.note) {
    panels.push(muted(shown.note));
  }

  for (const each of notices) each.dataset.outcome = '';
  // The patient's banner first, under the app bar, as on every screen about a patient (no allergy area when the
  // answer says nothing of them).
  const { shown: who, allergies } = bannerPatient(patient);
  screen.replaceChildren(patientBanner(who, { level: 0, allergies: patient.allergyStatus ? allergies : null }),
    head(context, patient), title(), el('div', { className: 'sc-stack' }, ...notices, el('div', { className: 'sc-split sc-split--even' }, ...panels)));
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
    // Saved, but no longer open to them (their chart closed meanwhile): the appointment as it now reads to them.
    await answered(screen, context, [answerNotice(answer.value.message, '', 'success')], answer.value.appointment ?? null);
    return;
  }
  const { failed } = answer;
  if (failed.kind === 'stopped') return;
  if (form && failed.kind === 'refused' && refuseFields(form, formNotice, failed.fields)) return;
  // Never sent: what was typed stays, to send again once a server answers.
  if (failed.kind === 'unreachable') {
    formNotice.replaceChildren(asAnswer(failureNotice(failed, 'Not saved.')));
    focusAnswer(formNotice);
    return;
  }
  // Refused for a rule (changed by someone else first, off the panel), not confirmed, or a problem: the appointment as
  // it is now, with why, so the person sees whether the change was saved.
  const why = asAnswer(failureNotice(failed, 'Not saved.'));
  await answered(screen, context, why ? [why] : []);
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
  const note = muted("This can't be undone.");
  note.id = id;
  return [id, note];
}

function arrival(screen, context, shown) {
  const section = titled('Arrival');
  const formNotice = formNoticePlace();
  const [noteId, note] = undoneNote();
  const version = shown.appointment.version;
  const ids = { patient: context.patient, appointment: context.id, version };
  // Each button only when the server says it can be saved now. Either sent, both wait for its answer. Refused after all
  // (the clock moved since the screen was drawn): the server's words, and the appointment read again (changed).
  const offered = [];
  const send = (command) => async () => {
    clearOutcome(screen);
    const sending = offered.reduce((inner, each) => () => busy(each, inner), () => ask(command, ids));
    await changed(screen, context, await sending(), null, formNotice);
  };
  if (shown.canCheckIn) offered.push(button('Check in', send('schedule_check_in'), 'sc-btn sc-btn--primary'));
  if (shown.canNoShow) offered.push(button('Mark as a no-show', send('schedule_no_show')));
  for (const each of offered) each.setAttribute('aria-describedby', noteId);
  section.append(formNotice, actions(...offered), note);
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
