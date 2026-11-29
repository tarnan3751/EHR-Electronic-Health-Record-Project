// What the administrator's views share (Staff, Audit and Inbox, and the emergency access review they open), and with
// them most of the other screens that ask the server: ask(), which runs a command and says how it didn't happen. Each
// asks the Rust side (src-tauri/src/admin.rs), which asks the server every time a screen is shown: nothing
// administrative is kept on this computer, so there is no offline version of these screens. How a request didn't
// happen comes back as its kind, which failureNotice (dom.js) says. The screens build their elements with dom.js and
// write times with time.js.
//
// Other areas still import dom.js's builders from here under these names, re-exported until they import them from
// dom.js themselves (announced is dom.js's asLive):
//   announced, busy, cell, dash, failureNotice, link, loading, showFields, table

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
