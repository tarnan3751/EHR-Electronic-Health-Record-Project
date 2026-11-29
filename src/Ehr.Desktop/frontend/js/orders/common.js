// What the orders screens share (frontend/js/orders/): the way between them inside the chart's screen, headings, the
// form's text fields, and times on the clinic's clock. Every request goes through the Rust side (src-tauri/src/
// orders.rs), which asks the server each time a screen is shown: nothing of an order, a result or a refill request is
// kept on this computer, so with no server a screen says it needs one. The words on screen are the web pages' and the
// server's; nothing here works out a warning, a flag or a rule. Imports only modules after it (main.js).

import { answerNotice, asAnswer, el, backLink, failureNotice, field, focusAnswer, pageHead, title } from '../dom.js';
import { clinicDay, clinicTime } from '../time.js';
import { ask } from '../admin/common.js';

export { ask } from '../admin/common.js';
export { asLive as announced, busy, failureNotice, link, loading, showFields } from '../dom.js';

// The clinic's time zone, as the server's last answer named it, to write its times in.
let zone = null;

export function setZone(given) {
  if (given) zone = given;
}

export const when = (at) => clinicTime(at, zone);
export const day = (at) => clinicDay(at, zone);

// The screens of one chart action, inside the chart's screen (patients/actions.js): `open(draw)` draws a screen over the
// one shown, `back(notice)` draws the one before again (asked of the server again, with a notice of what was just
// done), and `backLink()` is the way back for a screen's head, "Back to chart" from the first. Each draw is
// `draw(place, nav, notice)`; an answer that arrives once the person has gone elsewhere is dropped (`current`).
export function navigator(patient, screen) {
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
    backLink() {
      if (stack.length <= 1) return screen.backLink('Back to chart');
      return pageHead(backLink(stack.at(-2).backWords ?? 'Back', () => nav.back()));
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

// Reads a screen's answer: `{ value }`, or draws why there's none in `body` and returns null. "Try again" asks again.
export async function read(nav, mine, body, command, args, retry) {
  const { value, failed } = await ask(command, args);
  if (!nav.current(mine)) return null;
  if (failed) {
    const shown = failureNotice(failed, 'Not shown.', retry);
    body.replaceChildren(...(shown ? [shown] : []));
    return null;
  }
  setZone(value.clinicTimeZone);
  return value;
}

// A labeled text field with its place for an error and "(required)" where it is (dom.js field).
let fields = 0;

export function textField(label, name, { required = false, value = '', multiline = false, maxLength, readOnly = false, type = 'text', list } = {}) {
  const control = multiline ? el('textarea', { rows: 2 }) : el('input', { type, autocomplete: 'off' });
  control.value = value ?? '';
  control.readOnly = readOnly;
  if (maxLength) control.maxLength = maxLength;
  if (list) control.setAttribute('list', list);
  return field(label, name, control, { required, id: `orders-field-${++fields}` });
}

// The first field marked invalid, to take the focus after a refusal.
export function firstInvalid(form) {
  return form.querySelector('[aria-invalid="true"]');
}
