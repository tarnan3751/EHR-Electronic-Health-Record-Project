// What the schedule's screens share (view.js, appointment.js, book.js): the day, time, length and reason fields the
// booking and rescheduling forms have in common, as the web's _When.cshtml draws them; an appointment's status as a tag;
// and the way to a patient's chart in the Patients view. Days and times come written by the server on the clinic's
// clock: nothing here works one out from this computer's.

import { el } from '../dom.js';
import { showChart } from '../patients/parts.js';

// The patients a booking was sent for whose outcome wasn't confirmed (book.js): a later "already booked" for them may
// be that booking. Forgotten at sign-out (view.js) and once one of theirs is booked.
const unconfirmed = new Set();

export const markUnconfirmed = (patient) => unconfirmed.add(patient);
export const isUnconfirmed = (patient) => unconfirmed.has(patient);
export const confirmed = (patient) => unconfirmed.delete(patient);
export const forgetUnconfirmed = () => unconfirmed.clear();

// Each form's ids are its own: the schedule's screens and a chart's booking may each hold one.
let forms = 0;

// A field as the web's forms draw it: its label, "(required)" when it is, the control, and the place for its error
// (data-for, its name, for showFields).
export function labeled(words, required, name, control, prefix) {
  const id = `${prefix}-${name}`;
  control.id = id;
  control.name = name;
  control.className = 'sc-field__input';
  control.setAttribute('aria-describedby', `${id}-error`);
  if (required) control.required = true;
  const error = el('p', { className: 'sc-field__error', id: `${id}-error` });
  error.dataset.for = name;
  const label = el('label', { className: 'sc-field__label', htmlFor: id, textContent: words });
  if (required) label.append(' ', el('span', { textContent: '(required)' }));
  return el('div', { className: 'sc-field' }, label, control, error);
}

export const formPrefix = (kind) => `${kind}-${++forms}`;

// The day, time, length and reason fields, opening with `values` ({ day, time, minutes, reason }); `form` is what the
// server says they offer (WhenForm): the lengths, the time's label and the longest reason.
export function whenFields(form, values, prefix) {
  const day = el('input', { type: 'date', value: values.day ?? '' });
  const time = el('input', { type: 'time', value: values.time ?? '' });
  const minutes = el('select', {}, ...form.lengths.map((length) =>
    el('option', { value: String(length), textContent: `${length} minutes`, selected: length === values.minutes })));
  const reason = el('input', { value: values.reason ?? '', maxLength: form.reasonMaxLength, autocomplete: 'off' });
  return [
    labeled('Day', true, 'day', day, prefix),
    labeled(form.timeLabel, true, 'time', time, prefix),
    labeled('Length', false, 'minutes', minutes, prefix),
    labeled('Reason (shown to the patient)', true, 'reason', reason, prefix),
  ];
}

// What the when fields hold, for the command.
export function whenValues(form) {
  const minutes = Number.parseInt(form.elements.minutes.value, 10);
  return {
    day: form.elements.day.value,
    time: form.elements.time.value,
    minutes: Number.isNaN(minutes) ? null : minutes,
    reason: form.elements.reason.value,
  };
}

// An appointment's status, as the schedule page tags it: a warning for one cancelled or missed, a success once the
// patient was checked in.
export function statusTag(status, name) {
  const tone = status === 'cancelled' || status === 'noshow' ? ' sc-tag--warning' : status === 'fulfilled' ? ' sc-tag--success' : '';
  const tag = el('span', { className: `sc-tag${tone}`, textContent: name });
  tag.dataset.appointmentStatus = status;
  return tag;
}

// "Mar 4, 1970", as the staff pages write a date of birth, from "1970-03-04"; anything else as it is.
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

export function plainDate(date) {
  const parts = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date ?? '');
  return parts ? `${MONTHS[Number(parts[2]) - 1]} ${Number(parts[3])}, ${parts[1]}` : String(date ?? '');
}

// The patient's chart, in the Patients view, opened by its own function, as a chart chosen from its list: the view is
// chosen in the app bar first, as the person would.
export function openPatientChart(patient) {
  document.querySelector('#views a[data-view="patients-view"]')?.click();
  showChart({ id: patient.id, name: `${patient.familyName}, ${patient.givenName}`, mrn: patient.mrn, born: plainDate(patient.birthDate) });
}
