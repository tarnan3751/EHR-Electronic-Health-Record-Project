// What the vital signs and chart lists screens share (vitals.js, lists.js): the way between their own screens inside
// the place a chart action draws in (patients/actions.js), times on the clinic's clock, and a notice that takes the
// focus. Every screen is asked of the server each time it is drawn, through the Rust side (src-tauri/src/
// chart_editing.rs): nothing about the patient is kept here, and with no server a screen says it needs one.
//
// A flow is one chart action's screens, the first drawn in place of the chart, each next one in place of the one before.
// Each screen is a function `draw(notices)`, which asks the server and draws, with `notices` (what became of a write)
// under its heading. `back(notices)` draws the screen before again, fresh from the server, or, from the first, goes back
// to the chart, which is asked of the server again when anything was written (`changed`).

import { el } from '../dom.js';
import { announced } from '../admin/common.js';
import { clinicTime } from '../patients/parts.js';

export class Flow {
  constructor(patient, screen) {
    this.patient = patient;
    this.screen = screen;
    // Set once a write may have changed what the chart shows.
    this.changed = false;
    this.stack = [];
    this.current = null;
  }

  get element() {
    return this.screen.element;
  }

  isOpen() {
    return this.screen.isOpen();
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

  back(notices = []) {
    const before = this.stack.pop();
    if (!before) return this.screen.close({ refresh: this.changed });
    this.current = before;
    return before(notices);
  }

  // Whether `back` goes to the chart.
  get first() {
    return this.stack.length === 0;
  }

  // The way back, for a screen's head: "Back to chart" from the first screen, else `words`.
  backLink(words) {
    const link = el('a', { className: 'sc-back', href: '#', textContent: this.first ? 'Back to chart' : words });
    link.addEventListener('click', (event) => {
      event.preventDefault();
      this.back();
    });
    return el('div', { className: 'sc-pagehead' }, el('p', {}, link));
  }

  // Shows `content` in the flow's place, the focus on the first notice that asks for it, else the heading.
  show(...content) {
    this.element.replaceChildren(...content);
    (this.element.querySelector('[data-focus]') ?? this.element.querySelector('h2'))?.focus();
  }
}

// A screen's heading, which takes the focus when it opens.
export const heading = (text) => el('h2', { tabIndex: -1, textContent: text });

// A notice that says what a write did ("Saved."), announced, and given the focus when its screen is drawn.
export function done(state, text = '') {
  const shown = el('p', { className: 'sc-notice sc-notice--success', tabIndex: -1 }, el('span', { className: 'sc-notice__state', textContent: state }), text ? ` ${text}` : '');
  shown.dataset.focus = '';
  return announced(shown, 'success');
}

// A failure notice (admin/common.js, failureNotice) that takes the focus when its screen is drawn.
export function focused(shown) {
  if (shown) {
    shown.tabIndex = -1;
    shown.dataset.focus = '';
  }
  return shown;
}

// A moment on the clinic's clock, as the staff pages write it.
export const when = (moment, zone) => clinicTime(moment, zone);

// A link that acts on the page.
export function action(words, onClick, hidden = '') {
  const link = el('a', { href: '#', textContent: words });
  if (hidden) link.append(el('span', { className: 'sc-visually-hidden', textContent: hidden }));
  link.addEventListener('click', (event) => {
    event.preventDefault();
    onClick();
  });
  return link;
}
