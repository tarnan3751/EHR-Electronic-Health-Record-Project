// What the Patients view's screens share: times on the clinic's clock, the notices the Rust side words, whether a
// sign-out is under way, and the way between the list and a chart. Imports only dom.js.

import { el } from '../dom.js';

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

// A moment as the staff pages write it on the clinic's clock (ClinicTime.Format): "Nov 15, 2026 14:05 CST", or with
// `withTime` false the day alone, "Nov 15, 2026", as ClinicTime.Plain's "MMM d, yyyy". With no zone, or one this
// machine doesn't know, in UTC, labeled. The label is this machine's short name for the zone where the server may be
// configured with its own (Ehr:Clinic:TimeZoneAbbreviations).
export function clinicTime(moment, zone, withTime = true) {
  const date = new Date(moment);
  if (Number.isNaN(date.getTime())) return String(moment);
  const write = (timeZone) => {
    const parts = Object.fromEntries(new Intl.DateTimeFormat('en-US', {
      timeZone, year: 'numeric', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit',
      hourCycle: 'h23', timeZoneName: 'short',
    }).formatToParts(date).map((part) => [part.type, part.value]));
    const day = `${MONTHS[Number(parts.month) - 1]} ${parts.day}, ${parts.year}`;
    return withTime ? `${day} ${parts.hour}:${parts.minute} ${timeZone === 'UTC' ? 'UTC' : parts.timeZoneName}` : day;
  };
  try {
    return write(zone || 'UTC');
  } catch {
    return write('UTC');
  }
}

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

export function showChart(patient) {
  screens.chart(patient);
}
