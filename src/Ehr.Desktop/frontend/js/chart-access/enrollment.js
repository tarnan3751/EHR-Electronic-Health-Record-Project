// "Portal enrollment code", a chart action: the web chart's "Issue an enrollment code" (Chart.cshtml, Patient portal),
// for the patient to register in the portal. The code is shown once, here, and never kept: closing the screen
// empties it (patients/actions.js).

import { announced, ask, busy, failureNotice } from '../admin/common.js';
import { button, el } from '../dom.js';
import { listen } from '../tauri.js';
import { draw, head, muted } from './common.js';

const TITLE = 'Portal enrollment code';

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
    const why = failureNotice(failed, 'Not issued.');
    if (why) place.replaceChildren(why);
    return;
  }
  const shown = announced(el('section', { className: 'sc-notice sc-notice--info', tabIndex: -1 },
    el('p', {}, el('span', { className: 'sc-notice__state', textContent: 'Enrollment code.' }),
      ` Shown only once. Single use, valid for ${code.validDays} days.`),
    el('p', { className: 'mono-code', textContent: code.code })), 'info');
  place.replaceChildren(shown);
  // As on the chart: once shown, the button is gone; another code needs the screen opened again.
  issue.closest('.sc-actions').remove();
  shown.focus();
}
