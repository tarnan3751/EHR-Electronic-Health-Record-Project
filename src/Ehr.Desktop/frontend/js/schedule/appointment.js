// One appointment, a screen of the Schedule view (screens.js), as the web's appointment page shows it
// (Areas/Clinical/Pages/Schedule/Appointment.cshtml): who, when and why, its status, and, while it is still booked and
// the patient is on the clinician's panel, what can happen to it: check the patient in, mark a no-show, reschedule or
// cancel with a reason. The server decides whether it opens and may be changed (the chart's gate), holds each change to
// the page's rules and words, and refuses a change to an appointment someone else changed first; nothing is kept here.
// The patient's banner heads the screen, as on every page about a patient; "Open chart", beside "Back to schedule",
// opens the patient's chart in the Patients view.
//
// What a change came to is one notice, which takes the focus (dom.js answerNotice): under the title once the appointment
// is drawn again, or in the form's place when what was typed stays to be sent again.

import { actions, answerNotice, asAnswer, backLink, busy, button, el, failureNotice, focusAnswer, link, loading, muted, patientBanner, showFields } from '../dom.js';
import { ask } from '../admin/common.js';
import { bannerPatient, formPrefix, labeled, openPatientChart, statusTag, whenFields, whenValues } from './parts.js';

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

// The line above the title: the way back to the day, and, once the appointment names its patient, the way on to their
// chart beside it, with a list link's weight (docs/brand: sc-back).
function head(context, patient = null) {
  const line = el('p', {}, backLink('Back to schedule', () => context.screens.back()));
  if (patient) {
    line.append(' · ', link('Open chart', () => openPatientChart(patient,
      { words: 'Back to appointment', go: () => returnTo(context.patient, context.id) })));
  }
  return el('div', { className: 'sc-pagehead' }, line);
}

// Reads the appointment and draws it, with `notices` (what became of a change just sent) under its title. `fresh`: a new
// open, so the screen is emptied first, never showing the appointment before.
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
  if (shown.canChange) panels.push(arrival(screen, context, shown), reschedule(screen, context, shown), cancel(screen, context, shown));
  else if (shown.note) panels.push(muted(shown.note));

  for (const each of notices) each.dataset.outcome = '';
  // The patient's banner first, directly under the app bar, as on every screen about a patient (the Patients view's
  // chart too), then the line with the ways back and on, the title, and what a change came to and the panels two to a
  // row, a stack apart (docs/brand). The banner has no allergy area when the answer says nothing of them.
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
  if (form && failed.kind === 'refused' && Object.keys(failed.fields).length) {
    // One notice: the fields' messages beside them, any with no place on the form in it, and the cursor in the first.
    const rest = showFields(form, failed.fields);
    formNotice.replaceChildren(answerNotice('Not saved.', rest || 'Fix the highlighted fields and try again.', 'danger'));
    form.querySelector('[aria-invalid="true"]')?.focus();
    return;
  }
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
