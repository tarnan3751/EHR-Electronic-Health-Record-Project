// What the whole page shares, in one place. Imports nothing, so any module may import it.

// Whether the lock covers the window (lock.js sets it). Nothing under the lock redraws or reads a chart.
export let locked = false;

// Called with true as the lock (or the remote wipe's screen) covers the window, with false as the lock opens: what must
// not stay under it goes at once. In a microtask, as the body observers these replace were: after the lock has kept or
// restored the focus, and before any answer from the Rust side.
const lockWatchers = [];

export function onLockChange(fn) {
  lockWatchers.push(fn);
}

export function setLocked(value) {
  locked = value;
  queueMicrotask(() => {
    for (const watcher of lockWatchers) watcher(value);
  });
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

// Shows view `id` as its app bar link does, for modules below views.js. With `current`, the app bar keeps marking the
// view the person came from until they choose one. Resolves to whether it was shown (an unsaved note may keep them).
let show = async () => false;

export function setShowView(fn) {
  show = fn;
}

export function showView(id, { current = null } = {}) {
  return show(id, { current });
}
