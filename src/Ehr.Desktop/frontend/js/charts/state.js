// What the Offline charts view's parts share. Imports nothing.

// Whether the offline charts can be opened now (panel.js sets it from the Rust side's view).
export let offlineAvailable = false;

export function setOfflineAvailable(value) {
  offlineAvailable = value;
}

// The patient whose chart is open, or null (chart.js sets it).
export let selectedPatient = null;

export function setSelectedPatient(patient) {
  selectedPatient = patient;
}

// Shows a patient's chart again, keeping what's typed in the draft box: chart.js gives it, and the parts below it
// (drafts.js, recording.js) ask for it after a save, so neither imports chart.js.
let reopen = async () => {};

export function setReopenChart(fn) {
  reopen = fn;
}

export function reopenChart(patient) {
  return reopen(patient);
}
