// DOM helpers every view uses. Text goes in as text, never HTML. Imports nothing.

export const byId = (id) => document.getElementById(id);

export function el(tag, properties = {}, ...children) {
  const element = document.createElement(tag);
  Object.assign(element, properties);
  element.append(...children);
  return element;
}

// A button is secondary unless it says otherwise (docs/brand: Button).
export function button(label, onClick, className = 'sc-btn') {
  const element = el('button', { type: 'button', textContent: label, className });
  element.addEventListener('click', onClick);
  return element;
}

export function show(element, text) {
  element.hidden = !text;
  element.textContent = text ?? '';
}

// One version of a phrase or a draft, under its label.
export function version(label, ...content) {
  return el('div', { className: 'sc-version' }, el('dt', { className: 'sc-version__label', textContent: label }), el('dd', {}, ...content));
}

export function actions(...buttons) {
  return el('div', { className: 'sc-actions' }, ...buttons);
}

// Its state, then a sentence (docs/brand: Notice).
export function notice(state, text, tone = 'warning') {
  return el('p', { className: `sc-notice sc-notice--${tone}` }, el('span', { className: 'sc-notice__state', textContent: state }), ` ${text}`);
}

// A labeled field with the place for its error, tied to it for assistive technology (docs/brand: TextField). Each
// form's fields get ids of their own.
let fieldCount = 0;

export function field(label, name, control) {
  const id = `field-${++fieldCount}`;
  control.id = id;
  control.name = name;
  control.setAttribute('aria-describedby', `${id}-error`);
  const error = el('span', { className: 'sc-field__error', id: `${id}-error` });
  error.dataset.for = name;
  return el('div', { className: 'sc-field' }, el('label', { className: 'sc-field__label', htmlFor: id, textContent: label }), control, error);
}
