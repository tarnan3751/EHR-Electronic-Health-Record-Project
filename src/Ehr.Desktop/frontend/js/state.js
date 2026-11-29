// What the whole page shares, in one place. Imports nothing, so any module may import it.

// Whether the lock covers the window (lock.js sets it). Nothing under the lock redraws or reads a chart.
export let locked = false;

// Called with true as the lock (or the remote wipe's screen) covers the window, with false as the lock opens: what must
// not stay under it goes at once, before any event from the Rust side.
const lockWatchers = [];

export function onLockChange(fn) {
  lockWatchers.push(fn);
}

export function setLocked(value) {
  locked = value;
  for (const watcher of lockWatchers) watcher(value);
}

// Who is signed in, as the app bar names them (status.js sets it), or null.
export let account = null;

export function setAccount(value) {
  account = value;
}

// Redraws the page from the Rust side's view. main.js gives the redraw at start; anything below it that changed
// something asks for one here, so no module imports main.js.
let redraw = async () => {};

export function setRefresh(fn) {
  redraw = fn;
}

export function refresh() {
  return redraw();
}

// Shows a view from a module that can't import views.js (one below it in main.js's order), as choosing its app bar
// link does: `id` is the view's (its section's id, "patients-view"). With `current`, the app bar keeps marking that
// view instead, the one the person came from ("inbox", while a refill request opened from the inbox is on the chart),
// until they choose a view in the app bar or sign out. Resolves to whether it was shown (the view on screen may keep
// the person, as an unsaved note does). views.js gives the function.
let show = async () => false;

export function setShowView(fn) {
  show = fn;
}

export function showView(id, { current = null } = {}) {
  return show(id, { current });
}
