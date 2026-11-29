// "Issue an enrollment code", a chart action as on the web chart (Chart.cshtml, Patient portal), opening the screen
// "Enrollment code": a code for the patient to register in the portal. The code is shown once, here, and never kept: closing the screen
// empties it (patients/actions.js).

import { ask } from '../admin/common.js';
import { asAnswer, busy, button, el, failureNotice, focusAnswer, muted } from '../dom.js';
import { listen } from '../tauri.js';
import { chartChanged } from '../chart-editing/flow.js';
import { draw, head } from './common.js';

// The screen's title; the chart's action is "Issue an enrollment code" (index.js).
const TITLE = 'Enrollment code';

// The screen open, if any: the lock closes it, so the code isn't on screen again after the unlock.
let shown = null;
listen('lock', ({ payload }) => {
  if ((payload?.state === 'locked' || payload?.state === 'signedOut') && shown?.isOpen()) shown.close();
});
// And at once when the page itself covers the window ("Lock now", lock.js).
new MutationObserver(() => {
  if (document.body.classList.contains('desktop-locked') && shown?.isOpen()) shown.close();
}).observe(document.body, { attributes: true, attributeFilter: ['class'] });

export function openEnrollment(patient, screen) {
  shown = screen;
  // As the server's rule: only for a patient on the clinician's panel, never under emergency access alone.
  if (!patient.onPanel) {
    draw(screen, [...head(screen, TITLE), muted('To issue an enrollment code, add this patient to My patients.')]);
    return;
  }
  const place = el('div');
  const issue = button('Issue an enrollment code', () => busy(issue, () => issueCode(patient, screen, place, issue)), 'sc-btn sc-btn--primary');
  draw(screen, [...head(screen, TITLE), place, el('div', { className: 'sc-actions' }, issue)]);
}

async function issueCode(patient, screen, place, issue) {
  const { value: code, failed } = await ask('chart_enrollment_code', { patient: patient.id });
  if (!screen.isOpen()) return;
  if (!code) {
    // Not confirmed, a code may have been issued (and never shown): the chart is told all the same.
    if (failed.kind === 'unknown') chartChanged(patient.id);
    const why = asAnswer(failureNotice(failed, 'Not issued.'));
    if (why) {
      place.replaceChildren(why);
      focusAnswer(place);
    }
    return;
  }
  chartChanged(patient.id);
  // The answer to the action, focused and not announced (dom.js asAnswer). The answer gives how many days the code
  // works, not the day it ends.
  const shown = asAnswer(el('section', { className: 'sc-notice sc-notice--success' },
    el('p', {}, el('span', { className: 'sc-notice__state', textContent: 'Code issued.' }),
      ` Give it to the patient now. It isn't shown again and works once, for ${code.validDays} days.`),
    el('p', { className: 'mono-code', textContent: code.code })));
  place.replaceChildren(shown);
  // As on the chart: once shown, the button is gone; another code needs the screen opened again.
  issue.closest('.sc-actions').remove();
  focusAnswer(place);
}
