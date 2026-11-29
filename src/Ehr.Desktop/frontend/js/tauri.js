// The way to the Rust side. The page makes no network calls (AGENTS.md): it asks the Rust side through its commands
// (src-tauri/src/main.rs), and hears from it through events.

import { byId, fillNotice } from './dom.js';

export const { invoke } = window.__TAURI__.core;
export const { listen } = window.__TAURI__.event;

// From a sign-out until the next sign-in, a command refused because nobody is signed in (a chart asked for as the
// person signed out) says nothing: the sign-in form is all there is then (sign-in.js).
let signedOut = false;
export function setSignedOut(value) {
  signedOut = value;
  if (value) fillNotice(byId('request-error'), '', null);
}

// Runs a command. If it fails, says why, in the page's passive alert (#request-error) under the state "Not done."
// unless the words start with their own, and returns undefined.
export async function call(command, args) {
  try {
    const answer = await invoke(command, args);
    fillNotice(byId('request-error'), '', null);
    return answer;
  } catch (problem) {
    if (!signedOut) fillNotice(byId('request-error'), 'Not done.', String(problem), 'danger');
    return undefined;
  }
}

// What a command refused because the window locked or the sign-in ended does: main.js gives a redraw, so the lock or
// the sign-in takes the window (tauri.js comes after state.js in main.js's order, so it can't import it).
let onStopped = () => {};

export function setOnStopped(fn) {
  onStopped = fn;
}

// Runs a command: { value } with its answer, or { failed } with how it didn't happen, as its kind (failureNotice, dom.js,
// says it).
export async function ask(command, args) {
  try {
    return { value: await invoke(command, args) };
  } catch (problem) {
    const failed = problem?.kind ? problem : { kind: 'problem', words: String(problem) };
    if (failed.kind === 'stopped') onStopped();
    return { failed };
  }
}
