// What the whole page shares, in one place. Imports nothing, so any module may import it.

// Whether the lock covers the window (lock.js sets it). Nothing under the lock redraws or reads a chart.
export let locked = false;

export function setLocked(value) {
  locked = value;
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
