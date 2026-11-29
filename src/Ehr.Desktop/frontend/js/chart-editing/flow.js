// What the vital signs, chart lists and "Patient portal" screens share. Every screen is asked of the server each time
// it is drawn (chart_editing.rs): nothing about the patient is kept here.
//
// A flow is one chart action's screens. Each is `draw(notices)`, drawing with `notices` (what became of a write) under
// its heading. `back(notices)` draws the one before, fresh, or from the first goes back to the chart, asked again when
// anything was written (`changed`).

import { answerNotice, asAnswer, asLive, backLink, el, failureNotice, focusAnswer, link, notice, pageHead, showFields } from '../dom.js';

// Tells the chart behind the screen that a write may have changed what it shows (patients/chart.js listens). Sent
// after every write applied, and every one not confirmed.
export function chartChanged(patient) {
  document.dispatchEvent(new CustomEvent('swiftchart:chart-changed', { detail: { patient } }));
}

export class Flow {
  constructor(patient, screen) {
    this.patient = patient;
    this.screen = screen;
    // Set once a write may have changed what the chart shows.
    this.changed = false;
    this.stack = [];
    this.current = null;
    // What takes the focus the next time a screen is shown, instead of its answer or heading: a toggle that redrew it.
    this.focusNext = null;
  }

  get element() {
    return this.screen.element;
  }

  isOpen() {
    return this.screen.isOpen();
  }

  // A write was applied, or may have been: the chart is told now, and asked for again when the flow goes back to it.
  wrote() {
    this.changed = true;
    chartChanged(this.patient.id);
  }

  // Draws `draw` in place of the screen shown, which `back` returns to.
  go(draw, notices = []) {
    if (this.current) this.stack.push(this.current);
    return this.replace(draw, notices);
  }

  // Draws `draw` in place of the screen shown, without a way back to it (the same screen with other options).
  replace(draw, notices = []) {
    this.current = draw;
    return draw(notices);
  }

  // The same screen drawn again with other options by a toggle ("Show sensitive items"): the focus stays on the
  // toggle, found by `selector` in the new drawing.
  toggle(draw, selector) {
    this.focusNext = selector;
    return this.replace(draw);
  }

  back(notices = []) {
    const before = this.stack.pop();
    if (!before) return this.screen.close({ refresh: this.changed });
    this.current = before;
    return before(notices);
  }

  // Takes away earlier answers under the heading, once a form answers a later action in its own place.
  clearAnswers() {
    for (const old of this.element.querySelectorAll(':scope > [data-focus], :scope > .desktop-notice')) old.remove();
  }

  // Whether `back` goes to the chart.
  get first() {
    return this.stack.length === 0;
  }

  // The way back, for a screen's head: "Back to chart" from the first screen, else `words`.
  backLink(words) {
    return pageHead(backLink(this.first ? 'Back to chart' : words, () => this.back()));
  }

  // Shows `content` in the flow's place, the focus on the toggle that redrew it, else the notice that answers the
  // person's action, else the heading.
  show(...content) {
    this.element.replaceChildren(...content);
    const toggled = this.focusNext && this.element.querySelector(this.focusNext);
    this.focusNext = null;
    if (toggled) toggled.focus();
    else if (!focusAnswer(this.element)) this.element.querySelector('h2')?.focus();
  }
}

// A link that acts on the page, with `hidden` words after it for a screen reader only.
export function action(words, onClick, hidden = '') {
  const shown = link(words, () => onClick());
  if (hidden) shown.append(el('span', { className: 'sc-visually-hidden', textContent: hidden }));
  return shown;
}

// The answer to a write that didn't happen, or may have: "Not confirmed." with `check` (where to look before trying
// again), or failureNotice under `state`; focusable, or null when stopped.
export function writeFailed(failed, state, check) {
  if (failed.kind === 'unknown' && check) return answerNotice('Not confirmed.', check, 'warning');
  return asAnswer(failureNotice(failed, state));
}

// The guide's validation before a form is sent: `checks` ([name, missing, words], in the form's order), messages beside
// the fields, one notice in `place`, the cursor in the first. Returns whether anything was missing.
export function missing(form, place, checks, state = 'Not saved.') {
  const fields = Object.fromEntries(checks.filter(([, absent]) => absent).map(([name, , words]) => [name, [words]]));
  showFields(form, fields);
  const names = Object.keys(fields);
  if (!names.length) return false;
  place.replaceChildren(asLive(notice(state, 'Fix the highlighted fields and try again.', 'danger'), 'danger'));
  const first = form.elements[names[0]];
  (first instanceof Element ? first : first?.[0])?.focus();
  return true;
}
