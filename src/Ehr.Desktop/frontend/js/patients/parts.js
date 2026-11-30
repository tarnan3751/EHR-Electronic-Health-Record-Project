// What the Patients view's screens share: the notices the Rust side words, whether a
// sign-out is under way, and the way between the list and a chart. Imports only dom.js and time.js.

import { el } from '../dom.js';
import { clinicTime } from '../time.js';

// Times on the clinic's clock are time.js's; clinicTime stays here under its name for the screens that import it from
// this module.
export { clinicTime } from '../time.js';

// What each place shows: a redraw with the same notice leaves it alone, so the focus stays on what follows it and a
// role="status" place isn't announced again after every sync round.
const shownNotices = new WeakMap();

// A notice from the Rust side (patients.rs, Notice) into `place`: its state words, then its sentence, `{at}` written on
// the clinic's clock. None hides it. `offer` is what the caller adds after it, such as "Open in browser". Returns
// whether it was drawn again, so the caller adds that only then.
export function showNotice(place, notice, zone, offer = false) {
  const shown = JSON.stringify([notice, zone, offer]);
  if (shownNotices.get(place) === shown) return false;
  shownNotices.set(place, shown);
  place.hidden = !notice;
  if (!notice) {
    place.replaceChildren();
    return true;
  }
  const at = (text) => (notice.at == null ? text : text.replace('{at}', clinicTime(notice.at, zone)));
  place.className = `sc-notice sc-notice--${notice.tone}`;
  place.replaceChildren(
    ...(notice.state ? [el('span', { className: 'sc-notice__state', textContent: at(notice.state) })] : []),
    notice.state && notice.text ? ' ' : '',
    at(notice.text),
  );
  return true;
}

// `element` with these attributes set, such as its ARIA role or label.
export function withAttributes(element, attributes) {
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, value);
  return element;
}

// While a sign-out is under way (sign-in.js, through view.js), neither screen draws or asks the server anything.
export let signingOut = false;

export function setSigningOut(value) {
  signingOut = value;
}

// The way between the screens, given by view.js, so that neither screen imports the other.
let screens = { list: () => {}, chart: () => {} };

export function setScreens(given) {
  screens = given;
}

export function showList() {
  screens.list();
}

// Opens `patient`'s chart. `back`, for a chart opened from another view ({ words: "Back to inbox", go }): its page head
// offers that way back first, beside the way to the list. The caller shows the Patients view first (showView, state.js),
// keeping its own view current in the app bar while the chart is up.
export function showChart(patient, { back = null } = {}) {
  screens.chart(patient, { back });
}
