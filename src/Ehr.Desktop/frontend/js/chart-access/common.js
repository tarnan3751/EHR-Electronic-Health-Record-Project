// What the chart's "Patient portal" screens share (forms.js, proxies.js, enrollment.js): each is drawn in the place a
// chart action is given (patients/actions.js), asked of the Rust side (src-tauri/src/chart_access.rs), which asks the
// server every time a screen is shown. Nothing of these screens is kept on this computer, so with no server a screen
// says it needs one. How a request didn't happen is said by dom.js failureNotice; after a write, the chart behind is
// told (chart-editing/flow.js chartChanged).

import { el, focusAnswer, title } from '../dom.js';

// A screen's head: the way back, then its heading, which takes the focus when the screen opens (actions.js).
export function head(screen, words, back) {
  return [screen.backLink(back), title(2, words)];
}

// Draws `content` in the screen, unless it has closed since it was asked for. Returns whether it was drawn. The focus:
// with `focus` true, on the notice that answers the person's action (dom.js answerNotice, asAnswer), else the heading;
// with a selector, on what it finds (a toggle that redrew the screen), else as for true; with false, where it was.
export function draw(screen, content, focus = true) {
  if (!screen.isOpen()) return false;
  screen.element.replaceChildren(...content);
  if (!focus) return true;
  const found = typeof focus === 'string' && screen.element.querySelector(focus);
  if (found) found.focus();
  else if (!focusAnswer(screen.element)) screen.element.querySelector('h2')?.focus();
  return true;
}

// A select of `options` ([value, words]), as a form's field takes it.
export function select(options, chosen) {
  const control = el('select', { className: 'sc-field__input' });
  for (const [value, words] of options) control.append(el('option', { value: String(value), textContent: words, selected: String(value) === String(chosen) }));
  return control;
}

// A sheet (docs/brand: Sheet) with its heading.
export const sheet = (title, ...content) => el('div', { className: 'sc-sheet' }, el('h3', { textContent: title }), ...content);
