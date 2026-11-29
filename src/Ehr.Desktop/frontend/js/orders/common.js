// What the orders screens share (frontend/js/orders/): the way between them inside the chart's screen, headings, the
// form's text fields, and times on the clinic's clock. Every request goes through the Rust side (src-tauri/src/
// orders.rs), which asks the server each time a screen is shown: nothing of an order, a result or a refill request is
// kept on this computer, so with no server a screen says it needs one. The words on screen are the web pages' and the
// server's; nothing here works out a warning, a flag or a rule. Imports only modules after it (main.js).

import { answerNotice, asAnswer, backLink, el, failureNotice, field, focusAnswer, pageHead, showFields, title } from '../dom.js';
import { clinicDay, clinicTime } from '../time.js';
import { ask } from '../admin/common.js';

export { ask } from '../admin/common.js';

// The clinic's time zone, as the server's last answer named it (each answer's clinicTimeZone, taken by read()), to
// write its times in, on its clock and labeled (time.js).
let zone = null;

export const when = (at) => clinicTime(at, zone);
export const day = (at) => clinicDay(at, zone);

// The screens of one chart action, inside the chart's screen (patients/actions.js): `open(draw)` draws a screen over the
// one shown, `back(notice)` draws the one before again (asked of the server again, with a notice of what was just
// done), and `pageHead(...actions)` is the line above a screen's title: its way back, "Back to chart" from the first,
// and the screen's own actions on the right. `inbox`, for a screen opened from the inbox (inbox/view.js), is the way
// back to it: the first screen then has two ways back, the chart and the inbox. Each draw is `draw(place, nav,
// notice)`; an answer that arrives once the person has gone elsewhere is dropped (`current`).
export function navigator(patient, screen, { inbox = null } = {}) {
  const stack = [];
  let move = 0;
  const nav = {
    patient,
    current: (mine) => screen.isOpen() && mine === move,
    async open(draw, notice) {
      stack.push(draw);
      return show(draw, notice);
    },
    // A screen under the first, to go back to from it, without drawing it now.
    under(draw) {
      stack.push(draw);
      return nav;
    },
    async replace(draw, notice) {
      stack.pop();
      return nav.open(draw, notice);
    },
    async back(notice) {
      stack.pop();
      if (stack.length === 0) return screen.close({ refresh: true });
      return show(stack.at(-1), notice);
    },
    reload(notice) {
      return show(stack.at(-1), notice);
    },
    pageHead(...actions) {
      if (stack.length > 1) return pageHead(backLink(stack.at(-2).backWords ?? 'Back', () => nav.back()), ...actions);
      const chart = backLink('Back to chart', () => screen.close());
      return pageHead(inbox ? [chart, backLink('Back to inbox', inbox)] : chart, ...actions);
    },
  };

  async function show(draw, notice) {
    const mine = ++move;
    if (!screen.isOpen()) return;
    screen.element.replaceChildren();
    await draw(screen.element, nav, notice, mine);
  }

  return nav;
}

// A screen's heading, which takes the focus when the screen opens (patients/actions.js: an h2, under the banner's h1).
export const heading = (words) => title(2, words);

// A part of a screen, as a panel opened from the chart is (docs/brand: sc-sheet): its title over a hairline, then what
// is in it.
export const sheet = (words, ...content) => el('section', { className: 'sc-sheet' }, el('h3', { textContent: words }), ...content);

// What was just done, or why it wasn't, at the top of a screen: the answer to the person's action (dom.js
// answerNotice), so it takes the focus and isn't also announced. `notice` is { state, words, tone } or a failure from
// ask().
export function topNotice(notice) {
  if (!notice) return null;
  if (notice.kind) return asAnswer(failureNotice(notice, 'Not saved.'));
  return answerNotice(notice.state, notice.words ?? '', notice.tone ?? 'success');
}

// Draws `notice` first, then focuses it, or the heading when there is none.
export function focusFirst(place, head, notice) {
  const shown = topNotice(notice);
  if (shown) head.after(shown);
  if (!focusAnswer(shown)) head.focus();
}

// A form's answer to a refusal, in `place` (the form's notice place): with field messages, "Not saved." and the words
// of any field with no place on the form, or else `fix`, the messages beside their fields (dom.js showFields) and the
// cursor in the first field to fix; with none, the failure's own notice, which takes the focus. Returns whether it drew
// anything.
export function refusal(form, place, failed, fix = 'Fix the highlighted fields and try again.') {
  const fields = failed.kind === 'refused' ? failed.fields ?? {} : {};
  const elsewhere = showFields(form, fields);
  const words = Object.keys(fields).length > 0
    ? answerNotice('Not saved.', elsewhere || fix, 'danger')
    : asAnswer(failureNotice(failed, 'Not saved.'));
  place.replaceChildren(...(words ? [words] : []));
  const invalid = form.querySelector('[aria-invalid="true"]');
  if (invalid) invalid.focus();
  else focusAnswer(words);
  return Boolean(words);
}

// Reads a screen's answer: `{ value }`, or draws why there's none in `body` and returns null. "Try again" asks again.
export async function read(nav, mine, body, command, args, retry) {
  const { value, failed } = await ask(command, args);
  if (!nav.current(mine)) return null;
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', retry);
    body.replaceChildren(...(shown ? [shown] : []));
    return null;
  }
  if (value.clinicTimeZone) zone = value.clinicTimeZone;
  return value;
}

// A labeled text field with its place for an error and "(required)" where it is (dom.js field).
let fields = 0;

export function textField(label, name, { required = false, value = '', multiline = false, maxLength, readOnly = false, type = 'text', list, hint = '' } = {}) {
  const control = multiline ? el('textarea', { rows: 2 }) : el('input', { type, autocomplete: 'off' });
  control.value = value ?? '';
  control.readOnly = readOnly;
  if (maxLength) control.maxLength = maxLength;
  if (list) control.setAttribute('list', list);
  return field(label, name, control, { required, hint, id: `orders-field-${++fields}` });
}
