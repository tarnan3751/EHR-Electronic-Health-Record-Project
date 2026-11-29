// The Schedule view, for the registry (views.js): a clinician's day, as the web's schedule page shows it
// (Areas/Clinical/Pages/Schedule/Index.cshtml): whose day, which day, the day's heading with the days before and after,
// and its appointments, earliest first; and, a screen of its own over it (screens.js), one appointment
// (appointment.js). The day is the clinic's calendar day and every time is on its clock, as the server writes them:
// nothing here works one out from this computer's. Nothing is kept here: the day is asked of the server each time it is
// shown (src-tauri/src/schedule.rs), and each patient it names is a read the server records, so never from a redraw.

import { busy, byId, cell, el, empty, failureNotice, focusAnswer, link, loading, table } from '../dom.js';
import { screens } from '../screens.js';
import { ask } from '../admin/common.js';
import { showView } from '../state.js';
import { forgetAppointment, openAppointment, setReturnToAppointment } from './appointment.js';
import { forgetUnconfirmed, statusTag } from './parts.js';

const section = byId('schedule');
const place = byId('schedule-day');
const form = byId('schedule-filters');
const show = form.querySelector('button');

// Back from an appointment, the day is asked again where it stands, so a change made there shows; the appointment
// left is forgotten, so an answer still on its way for it is never drawn.
const shown = screens(section, (name) => {
  forgetAppointment();
  if (name === 'main') load();
});

// The day asked for: the clinician and the day, both the server's defaults (the signed-in clinician, the clinic's
// today) until chosen. A choice (a day paged to, the form's) lasts until the view is left or chosen again, which opens
// the clinic's today again, as the web's Schedule link does.
let asked = { clinician: null, day: null };
// The day openScheduleDay asks the view to open on, taken by open() in place of today.
let pending = null;
// Moves on with each load, so an answer overtaken by a later one isn't drawn.
let loads = 0;
// A notice to draw above the next day drawn, once (openScheduleDay).
let carried = null;

async function load(focus) {
  const mine = ++loads;
  if (!place.firstChild) place.replaceChildren(loading());
  const { value: day, failed } = await busy(show, () => ask('schedule_day', asked));
  if (mine !== loads) return;
  if (failed) {
    const notice = failureNotice(failed, 'Not shown.', async () => {
      await load();
      place.querySelector('h2, .sc-notice')?.focus();
    });
    if (notice) place.replaceChildren(...take(), notice);
    return;
  }
  draw(day);
  if (focus) focus();
}

// The notice carried to this day, if any, once.
function take() {
  const notice = carried;
  carried = null;
  return notice ? [notice] : [];
}

function draw(day) {
  // The form shows the day shown, which the server may have chosen.
  asked = { clinician: day.clinician, day: day.day };
  const clinician = form.elements.clinician;
  clinician.replaceChildren(...day.clinicians.map((each) =>
    el('option', { value: each.id, textContent: each.name, selected: each.id === day.clinician })));
  form.elements.day.value = day.day;

  const previous = el('button', { type: 'button', className: 'sc-btn sc-btn--compact', textContent: 'Previous day' });
  const next = el('button', { type: 'button', className: 'sc-btn sc-btn--compact', textContent: 'Next day' });
  previous.addEventListener('click', () => go(day.previousDay, previous));
  next.addEventListener('click', () => go(day.nextDay, next));
  const nav = el('nav', {}, el('ul', { className: 'sc-actions' }, el('li', {}, previous), el('li', {}, next)));
  nav.setAttribute('aria-label', 'Days');
  const heading = el('div', { className: 'sc-sectionhead' }, el('h2', { tabIndex: -1, textContent: day.heading }), nav);

  if (!day.appointments.length) {
    place.replaceChildren(...take(), heading, empty('No appointments on this day.'));
    return;
  }
  const rows = day.appointments.map((appointment) => {
    const opening = () => openAppointment(shown, appointment.patientId, appointment.id);
    const open = link('Open', opening);
    open.setAttribute('aria-label', `Open appointment: ${appointment.patientName}, ${appointment.time}`);
    const row = el('tr', {},
      cell('sc-table__mono', appointment.time),
      // The patient's name opens the appointment too, as the web day's links lead to the patient.
      cell('sc-table__fit', link(appointment.patientName, opening), ' ', el('span', { className: 'sc-table__mono sc-table__muted', textContent: appointment.patientMrn })),
      appointment.reason == null ? cell('sc-table__muted', 'Not one of your patients') : cell('', appointment.reason),
      cell('', statusTag(appointment.status, appointment.statusName)),
      cell('sc-table__actions', open));
    row.dataset.appointment = appointment.status;
    return row;
  });
  place.replaceChildren(...take(), heading, table('', [['Time', 'sc-table__fit'], ['Patient', 'sc-table__fit'], ['Reason'], ['Status', 'sc-table__fit'], ['', 'sc-table__actions']], rows));
}

// The day before or after: its button keeps the focus once the day is drawn again, as on the web page's link.
// Moving to another day or clinician leaves any appointment still being opened: it is never shown over the day.
function leaveAppointment() {
  forgetAppointment();
  shown.main();
}

function go(day, from) {
  leaveAppointment();
  asked = { ...asked, day };
  const which = from.textContent;
  load(() => [...place.querySelectorAll('nav button')].find((button) => button.textContent === which)?.focus());
}

form.addEventListener('submit', (event) => {
  event.preventDefault();
  leaveAppointment();
  asked = { clinician: form.elements.clinician.value || null, day: form.elements.day.value || null };
  load(() => place.querySelector('h2')?.focus());
});

// Signed out, nothing of the day stays on the page.
function clear() {
  loads++;
  forgetAppointment();
  forgetUnconfirmed();
  shown.main();
  carried = null;
  pending = null;
  asked = { clinician: null, day: null };
  place.replaceChildren();
  form.elements.clinician.replaceChildren();
  form.elements.day.value = '';
  section.querySelector('[data-screen="appointment"]').replaceChildren();
}

// The focus once a day is drawn: the notice carried to it, which answers what the person did (dom.js answerNotice),
// or else the day's heading.
const focusDay = () => focusAnswer(place) || place.querySelector('h2')?.focus();

// The Schedule view on `day` for `clinician` (null for the server's defaults), chosen as in the app bar, with `notice`
// above the day: how a booking whose outcome wasn't confirmed shows whether it was made. The notice takes the focus.
export function openScheduleDay(clinician, day, notice = null) {
  carried = notice;
  const viewLink = document.querySelector('#views a[data-view="schedule"]');
  if (viewLink?.getAttribute('aria-current') === 'page') {
    leaveAppointment();
    asked = { clinician, day: day || null };
    load(focusDay);
  } else {
    pending = { clinician, day: day || null };
    viewLink?.click();
  }
}

// Back from a chart an appointment's "Open chart" opened: the view on the day it showed, the appointment over it again,
// the focus on its title.
setReturnToAppointment(async (patient, id) => {
  pending = { ...asked };
  if (!(await showView('schedule'))) {
    pending = null;
    return;
  }
  await openAppointment(shown, patient, id);
});

export const scheduleView = {
  id: 'schedule',
  for: 'clinician',
  // Shown, or chosen again in the app bar: the clinic's today for the signed-in clinician, from the server, on the main
// screen (or the day openScheduleDay asked for).
  open() {
    forgetAppointment();
    shown.main();
    section.querySelector('[data-screen="appointment"]').replaceChildren();
    // Opened by openScheduleDay with a notice: once the day is drawn, the notice takes the focus from the view's title.
    const answering = pending != null && carried != null;
    asked = pending ?? { clinician: null, day: null };
    pending = null;
    load(answering ? focusDay : undefined);
  },
  // Left for another view: whatever appointment was being opened is forgotten.
  leave() {
    forgetAppointment();
  },
  close: clear,
};
