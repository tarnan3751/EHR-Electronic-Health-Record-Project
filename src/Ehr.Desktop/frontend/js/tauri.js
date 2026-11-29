// The way to the Rust side. The page makes no network calls (AGENTS.md): it asks the Rust side through its commands
// (src-tauri/src/main.rs), and hears from it through events.

import { byId, show } from './dom.js';

export const { invoke } = window.__TAURI__.core;
export const { listen } = window.__TAURI__.event;

// Runs a command. If it fails, says why and returns undefined.
export async function call(command, args) {
  try {
    const answer = await invoke(command, args);
    show(byId('request-error'), null);
    return answer;
  } catch (problem) {
    show(byId('request-error'), String(problem));
    return undefined;
  }
}
