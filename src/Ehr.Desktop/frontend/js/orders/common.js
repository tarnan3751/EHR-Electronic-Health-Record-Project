// What the orders screens share. Every screen is asked of the server each time it is shown (orders.rs): nothing of an
// order, a result or a refill request is kept here, and nothing here works out a warning, a flag or a rule.

import { answerNotice, asAnswer, backLink, el, failureNotice, field, focusAnswer, pageHead, refuseFields, showFields } from '../dom.js';
import { clinicDay, clinicTime } from '../time.js';
import { ask } from '../tauri.js';

// The clinic's time zone, as the last answer read() took named it.
let zone = null;

export const when = (at) => clinicTime(at, zone);
export const day = (at) => clinicDay(at, zone);

// The screens of one chart action: `open(draw)` over the one shown, `back(notice)` to the one before, asked again, and
// `pageHead(...actions)`, "Back to chart" from the first (and "Back to inbox" with `inbox`). Each draw is `draw(place,
// nav, notice, mine)`; a late answer is dropped (`current(mine)`).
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

// The orders' kinds, as the web's order pages name them.
export const typeNames = { lab: 'Lab', imaging: 'Imaging', medication: 'Medication', referral: 'Referral' };

// What was just done, or why not, at the top of a screen, as the answer. `notice`: { state, words, tone } or a failure.
function topNotice(notice) {
  if (!notice) return null;
  if (notice.kind) return asAnswer(failureNotice(notice, 'Not saved.'));
  return answerNotice(notice.state, notice.words ?? '', notice.tone ?? 'success');
}

// Draws `notice` first, then focuses it, or the heading when there is none.
export function focusFirst(head, notice) {
  const shown = topNotice(notice);
  if (shown) head.after(shown);
  if (!focusAnswer(shown)) head.focus();
}

// A form's answer to a failure, in `place`: field messages (refuseFields, `fix` as its words), else the failure's own
// notice, focused. Returns whether it drew anything.
export function refusal(form, place, failed, fix) {
  if (refuseFields(form, place, failed.kind === 'refused' ? failed.fields : null, { fix, orAnswer: true })) return true;
  showFields(form, {});
  const words = asAnswer(failureNotice(failed, 'Not saved.'));
  place.replaceChildren(...(words ? [words] : []));
  focusAnswer(words);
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
