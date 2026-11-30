// What the schedule's screens share. Days and times come written by the server on the clinic's clock: nothing here
// works one out from this computer's.

import { el, field, tag } from '../dom.js';
import { plainDate } from '../time.js';
import { showChart } from '../patients/parts.js';
import { showView } from '../state.js';


// The patients a booking was sent for whose outcome wasn't confirmed (book.js): a later "already booked" for them may
// be that booking. Forgotten at sign-out (view.js) and once one of theirs is booked.
const unconfirmed = new Set();

export const markUnconfirmed = (patient) => unconfirmed.add(patient);
export const isUnconfirmed = (patient) => unconfirmed.has(patient);
export const confirmed = (patient) => unconfirmed.delete(patient);
export const forgetUnconfirmed = () => unconfirmed.clear();

// Each form's ids are its own: the schedule's screens and a chart's booking may each hold one.
let forms = 0;

// A field as the web's forms draw it (dom.js field), its id `${prefix}-${name}`.
export const labeled = (words, required, name, control, prefix) => field(words, name, control, { required, id: `${prefix}-${name}` });

export const formPrefix = (kind) => `${kind}-${++forms}`;

// A time on the clinic's 24-hour clock as text ("14:30"), not a time control, which would show this computer's own
// form. Also the results' "Time collected".
export function clockInput(label, name, value, id) {
  const control = el('input', { value: value ?? '', maxLength: 5, autocomplete: 'off', spellcheck: false });
  return field(label, name, control, { required: true, hint: '24-hour clock, as 14:30.', id });
}

// The server's label for the time ("Time, clinic time", the web's), written as the guide writes a field's clock:
// "Time (clinic time)".
const clockLabel = (label) => label.replace(/^([^,()]+), ([^,()]+)$/, '$1 ($2)');

// The day, time, length and reason fields, opening with `values` ({ day, time, minutes, reason }); `form` is what the
// server says they offer (WhenForm): the lengths, the time's label and the longest reason.
export function whenFields(form, values, prefix) {
  const day = el('input', { type: 'date', value: values.day ?? '' });
  const minutes = el('select', {}, ...form.lengths.map((length) =>
    el('option', { value: String(length), textContent: `${length} minutes`, selected: length === values.minutes })));
  const reason = el('input', { value: values.reason ?? '', maxLength: form.reasonMaxLength, autocomplete: 'off' });
  return [
    labeled('Day', true, 'day', day, prefix),
    clockInput(clockLabel(form.timeLabel), 'time', values.time, `${prefix}-time`),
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
  const tone = status === 'cancelled' || status === 'noshow' ? 'warning' : status === 'fulfilled' ? 'success' : '';
  const shown = tag(name, tone);
  shown.dataset.appointmentStatus = status;
  return shown;
}

// The patient as an appointment's answer names them, for patientBanner and the chart.
export function bannerPatient(patient) {
  const items = patient.allergyStatus === 'listed'
    ? patient.allergies.map((allergy) => (typeof allergy === 'string'
      ? { display: allergy, reaction: null, high: false }
      : { display: allergy.display, reaction: allergy.reaction ?? null, high: Boolean(allergy.high ?? allergy.criticality === 'high') }))
    : [];
  return {
    shown: { name: `${patient.familyName}, ${patient.givenName}`, mrn: patient.mrn, born: plainDate(patient.birthDate), gender: patient.gender ?? '' },
    allergies: { items, status: patient.allergyStatus },
  };
}

// The patient's chart in the Patients view, Schedule kept current in the app bar and `back` offered first.
export async function openPatientChart(patient, back) {
  if (!(await showView('patients-view', { current: 'schedule' }))) return;
  const { shown } = bannerPatient(patient);
  showChart({ id: patient.id, name: shown.name, mrn: shown.mrn, born: shown.born }, { back });
}
