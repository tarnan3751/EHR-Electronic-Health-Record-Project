// What the administrator's views share (Staff, Audit and Inbox, and the emergency access review they open), and with
// them most of the other screens that ask the server: ask(), which runs a command and says how it didn't happen. Each
// asks the Rust side (src-tauri/src/admin.rs), which asks the server every time a screen is shown: nothing
// administrative is kept on this computer, so there is no offline version of these screens. How a request didn't
// happen comes back as its kind, which failureNotice (dom.js) says.
//
// The builders the screens used to take from here are dom.js's and time.js's, re-exported under their old names so the
// screens keep working while they move to importing them from there:
//   announced      dom.js asLive
//   failureNotice, showFields, busy, cell, dash, table, link, loading   dom.js, the same names
//   clinicTime     time.js clinicTime, given the clinic's zone as the latest answer named it (none of the
//                  administrator's answers names one)
//   utc            time.js utcTime

import { clinicZone, clinicTime as onClinicClock, utcTime } from '../time.js';
import { refresh } from '../state.js';
import { invoke } from '../tauri.js';

export { asLive as announced, busy, cell, dash, failureNotice, link, loading, showFields, table } from '../dom.js';

// Runs a command: { value } with its answer, or { failed } with how it didn't happen.
export async function ask(command, args) {
  try {
    return { value: await invoke(command, args) };
  } catch (problem) {
    const failed = problem?.kind ? problem : { kind: 'problem', words: String(problem) };
    // The redraw lets the lock or the sign-in take the window.
    if (failed.kind === 'stopped') refresh();
    return { failed };
  }
}

// A time as the audit pages give it: UTC, to the second; the caller labels it "UTC".
export const utc = utcTime;

// A time as the inbox gives it, on the clinic's clock and labeled: "Nov 29, 2026 14:05 CST". The administrator's
// inbox answer names no zone, so this is the zone the latest answer named, or UTC, labeled, when none has.
export const clinicTime = (at) => onClinicClock(at, clinicZone());
