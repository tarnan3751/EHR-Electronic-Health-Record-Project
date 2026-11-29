// What the administrator's views share (Staff, Audit and Inbox, and the emergency access review they open). Each asks
// the Rust side (src-tauri/src/admin.rs), which asks the server every time a screen is shown: nothing administrative
// is kept on this computer, so there is no offline version of these screens. How a request didn't happen comes back
// as its kind, and is said here as the kind asks:
//   unreachable  the screen needs a server: a warning, with "Try again" where reading again is what's wanted
//   unknown      a write sent and not confirmed: its words as a warning, never sent again; the caller reloads, so the
//                person sees whether it was applied
//   refused      the server's words in the danger notice; a form's field messages beside their fields (showFields)
//   stopped      locked, signed out or the sign-in over: nothing is drawn, and the lock or the sign-in takes over
//   problem      anything else, in the danger notice

import { button, el, notice } from '../dom.js';
import { refresh } from '../state.js';
import { invoke } from '../tauri.js';

// Runs an administration command: { value } with its answer, or { failed } with how it didn't happen.
export async function ask(command, args) {
  try {
    return { value: await invoke(command, args) };
  } catch (problem) {
    const failed = problem?.kind ? problem : { kind: 'problem', words: String(problem) };
    // The redraw lets the lock or the sign-in take the window.
    if (failed.kind === 'stopped') refresh();
    return { failed };
  }
}

// A notice for the person to hear when it appears: a warning or danger as an alert, anything else as a status.
export function announced(element, tone) {
  element.setAttribute('role', tone === 'danger' || tone === 'warning' ? 'alert' : 'status');
  return element;
}

// Words that start with a state of their own ("Not saved. The clinic's server can't be reached.") keep it; others
// take `state`.
function stated(state, words, tone) {
  const own = /^([^.]{1,30}\.)\s+(.+)$/s.exec(words);
  const hasOwn = own && own[1].split(' ').length <= 3;
  return announced(hasOwn ? notice(own[1], own[2], tone) : notice(state, words, tone), tone);
}

// The notice for a request that didn't happen, or none when there's nothing to draw (stopped). `state` is the word a
// refusal or a problem starts with: "Not saved." for a write, "Not shown." for a read. `retry`, when given, is what
// "Try again" does when no server answered.
export function failureNotice(failed, state, retry) {
  switch (failed.kind) {
    case 'stopped':
      return null;
    case 'unreachable': {
      const offline = announced(notice('Offline.', `This needs the clinic's server or the cloud server. ${failed.words}`), 'warning');
      if (!retry) return offline;
      const again = button('Try again', () => busy(again, retry));
      return el('div', { className: 'desktop-notice' }, offline, el('div', { className: 'sc-actions' }, again));
    }
    case 'unknown':
      return stated('Not confirmed.', failed.words, 'warning');
    default:
      return stated(state, failed.words, 'danger');
  }
}

// A form's field messages beside their fields (each field's error has data-for, its name), and the words of any field
// with no place on the form, for the notice above it.
export function showFields(form, fields = {}) {
  const placed = new Set();
  for (const span of form.querySelectorAll('[data-for]')) {
    const name = span.dataset.for;
    const messages = fields[name] ?? [];
    span.textContent = messages.join(' ');
    if (messages.length) placed.add(name);
    const control = form.elements[name];
    if (control instanceof Element) {
      if (messages.length) control.setAttribute('aria-invalid', 'true');
      else control.removeAttribute('aria-invalid');
    }
  }
  return Object.entries(fields).filter(([name]) => !placed.has(name)).flatMap(([, messages]) => messages).join(' ');
}

// Disables `control` while `work` runs, so nothing is sent twice from it.
export async function busy(control, work) {
  control.disabled = true;
  try {
    return await work();
  } finally {
    control.disabled = false;
  }
}

// A time as the audit pages give it: UTC, to the second.
export const utc = (at) => new Date(at).toISOString().slice(0, 19).replace('T', ' ');

// A time as the inbox gives it ("Nov 29, 2026 14:05"), in this computer's time zone, the clinic's.
const months = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const two = (number) => String(number).padStart(2, '0');

export function clinicTime(at) {
  const time = new Date(at);
  return `${months[time.getMonth()]} ${time.getDate()}, ${time.getFullYear()} ${two(time.getHours())}:${two(time.getMinutes())}`;
}

// Table cells: plain, in a class, or the muted dash of an empty one.
export const cell = (className, ...content) => el('td', { className }, ...content);
export const dash = () => el('td', { className: 'sc-table__muted', textContent: '—' });

// A table with its header row (docs/brand: Table), scrolling sideways in its wrap when it must.
export function table(wrapClass, headings, rows) {
  const head = el('tr', {}, ...headings.map(([text, className = '']) => {
    const th = el('th', { scope: 'col', className });
    if (text) th.textContent = text;
    else th.append(el('span', { className: 'sc-visually-hidden', textContent: 'Actions' }));
    return th;
  }));
  return el('div', { className: `sc-table-wrap ${wrapClass}`.trim() }, el('table', { className: 'sc-table' }, el('thead', {}, head), el('tbody', {}, ...rows)));
}

// A link that acts on the page, as the app bar's do.
export function link(words, onClick, className = '') {
  const element = el('a', { href: '#', textContent: words, className });
  element.addEventListener('click', (event) => {
    event.preventDefault();
    onClick(event);
  });
  return element;
}

// While a screen waits for the server.
export const loading = () => announced(el('p', { className: 'sc-status', textContent: 'Loading…' }), 'info');
