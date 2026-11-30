// Dates and times as the staff pages write them (docs/brand: Dates), the one place the desktop formats them. Imports
// nothing.
//
// A moment is on the clinic's clock, 24-hour, labeled with the zone: "Nov 15, 2026 14:05 CST". A day alone needs no
// label: "Nov 15, 2026". Never this computer's zone, and never ISO on screen. The one exception is the audit log,
// which is in UTC, labeled "UTC" (utcTime).
//
// `zone` is the clinic's IANA time zone as an answer names it (`clinicTimeZone` on the server's answers and on the
// offline charts). With none, or one this computer doesn't know, a moment is written in UTC, labeled "UTC", never on
// this computer's clock. The label is this computer's short name for the zone ("CST"), or its offset ("GMT-6") where
// it has none.

export const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

// The clinic's zone as the latest answer named it, for a time whose own answer names none (the status line's "Checked
// at"). Every zone the functions below are given is remembered here.
let knownZone = null;

export function clinicZone() {
  return knownZone;
}

function parts(date, zone) {
  const format = new Intl.DateTimeFormat('en-US', {
    timeZone: zone, year: 'numeric', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit',
    hourCycle: 'h23', timeZoneName: 'short',
  });
  return Object.fromEntries(format.formatToParts(date).map((part) => [part.type, part.value]));
}

// The moment's parts on the clinic's clock, or in UTC when the zone is missing or unknown here; null when `moment`
// isn't a time.
function onClock(moment, zone) {
  const date = new Date(moment);
  if (Number.isNaN(date.getTime())) return null;
  if (zone) {
    try {
      const shown = parts(date, zone);
      knownZone = zone;
      return shown;
    } catch {
      // A zone this computer doesn't know: UTC, labeled, below.
    }
  }
  return { ...parts(date, 'UTC'), timeZoneName: 'UTC' };
}

// "Nov 15, 2026 14:05 CST", or with `withTime` false the day alone, "Nov 15, 2026" (ClinicTime.Format and Plain).
// Anything that isn't a time is returned as it is.
export function clinicTime(moment, zone, withTime = true) {
  const p = onClock(moment, zone);
  if (!p) return String(moment ?? '');
  const day = `${MONTHS[Number(p.month) - 1]} ${Number(p.day)}, ${p.year}`;
  return withTime ? `${day} ${p.hour}:${p.minute} ${p.timeZoneName}` : day;
}

// The day a moment falls on, on the clinic's clock: "Nov 15, 2026".
export const clinicDay = (moment, zone) => clinicTime(moment, zone, false);

// The time alone, labeled: "14:05 CST", where the day goes without saying (today's status line).
export function clinicClock(moment, zone) {
  const p = onClock(moment, zone);
  return p ? `${p.hour}:${p.minute} ${p.timeZoneName}` : String(moment ?? '');
}

// A calendar date with no time and so no zone, as a date of birth or an onset is sent ("1970-03-04"): "Mar 4, 1970".
// Anything else is returned as it is.
export function plainDate(date) {
  const found = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date ?? '');
  return found ? `${MONTHS[Number(found[2]) - 1]} ${Number(found[3])}, ${found[1]}` : String(date ?? '');
}

// A moment as the audit pages give it: UTC, to the second, "2026-11-15 20:05:00". The caller labels it "UTC", in the
// column's heading ("When (UTC)") or after the value.
export const utcTime = (moment) => new Date(moment).toISOString().slice(0, 19).replace('T', ' ');
