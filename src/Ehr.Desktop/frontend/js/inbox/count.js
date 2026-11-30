// The app bar's inbox count, as the web's app bar shows it (Pages/Shared/_Layout.cshtml): beside "Inbox", how many items
// in the account's own inbox need action, for a clinician and an administrator alike, and nothing when none do. Asked
// of the server (inbox_count) on every redraw while signed in, unlocked and online (main.js: a sign-in, the lock
// opening, each sync round's "changed"), as the Inbox view's lists load, and right after an action that answers an item,
// so the number never lags the person's own click. Not a live region, and written only when the number changes.
//
// Quiet: a count that isn't answered leaves the bar as it was. Of asks that overlap, only the latest one's answer is
// drawn. Offline, no number: the last one may no longer be true, and the Inbox needs a server (main.js clears it).
//
// When an answer changes the number, the document hears COUNT_CHANGED, so an Inbox list on screen is read again
// (inbox/view.js); not when the list's own reading asked (`listRead`), nor when the number is cleared.

import { byId, el } from '../dom.js';
import { account, locked } from '../state.js';
import { invoke } from '../tauri.js';

const count = byId('inbox-count');
// The number drawn (0: none), and the latest ask's.
let drawn = 0;
let asks = 0;

export const COUNT_CHANGED = 'swiftchart:inbox-count';

// In the web's markup: read as "Inbox, 3 to do". Whether the number changed.
function draw(waiting) {
  if (waiting === drawn) return false;
  drawn = waiting;
  count.hidden = waiting === 0;
  count.replaceChildren(...(waiting === 0 ? [] : [
    el('span', { className: 'sc-visually-hidden', textContent: ', ' }),
    String(waiting),
    el('span', { className: 'sc-visually-hidden', textContent: ' to do' }),
  ]));
  return true;
}

export async function countInbox({ listRead = false } = {}) {
  if (locked || account == null) return;
  const asked = ++asks;
  let answer;
  try {
    answer = await invoke('inbox_count');
  } catch {
    return;
  }
  if (asked !== asks || locked || account == null) return;
  if (Number.isInteger(answer?.waiting) && draw(Math.max(answer.waiting, 0)) && !listRead) {
    document.dispatchEvent(new CustomEvent(COUNT_CHANGED));
  }
}

// Signed out, or offline: no number, and none on its way.
export function clearInboxCount() {
  asks += 1;
  draw(0);
}
