// What the Patients view's screens share: times on the clinic's clock, the notices the Rust side words, and the way
// between the list and a chart. Imports only dom.js.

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

// A notice from the Rust side (patients.rs, Notice) into `place`: its state words, then its sentence, `{at}` written on
// the clinic's clock. None hides it.
export function showNotice(place, notice, zone) {
  place.hidden = !notice;
  if (!notice) {
    place.replaceChildren();
    return;
  }
  const at = (text) => (notice.at == null ? text : text.replace('{at}', clinicTime(notice.at, zone)));
  place.className = `sc-notice sc-notice--${notice.tone}`;
  place.replaceChildren(
    ...(notice.state ? [el('span', { className: 'sc-notice__state', textContent: at(notice.state) })] : []),
    notice.state && notice.text ? ' ' : '',
    at(notice.text),
  );
}

// `element` with these attributes set, such as its ARIA role or label.
export function withAttributes(element, attributes) {
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, value);
  return element;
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
