// What the chart offers for a patient off the clinician's panel, and for the panel itself, as the web chart does
// (Chart.cshtml, Reason.cshtml): the Reason screen that starts break-the-glass access ("Break the glass"), the notice of
// a chart open under it, and "Add to my patients" / "Remove from my patients". The rules and the words of a refusal are
// the server's (src-tauri/src/patients.rs).

import { ask } from '../tauri.js';
import { asAnswer, busy, button, byId, el, failureNotice, field, focusAnswer, notice, showFields, title } from '../dom.js';

// How long an access lasts, as the Reason page says it (BreakGlass.Duration).
const HOURS = 4;

// The chart's "Break the glass." notice under its page head, as the web chart has it, or none: a standing notice.
export function showEmergencyBanner(until, write) {
  const place = byId('patient-emergency');
  place.hidden = !until;
  place.replaceChildren(...(until
    ? [notice('Break the glass.', `Not one of your patients. Access is audited until ${write(until)}.`, 'danger')]
    : []));
}

// The Reason page in `place`. `then.started` once the access is recorded; `then.unknown(notice)` when it wasn't
// confirmed. The button stays disabled until that is settled, so a second press can't record a second access.
export function drawReason(place, patient, then) {
  // The page's title, as the web's Reason page has it: no banner is drawn over it, only whose chart it is.
  const heading = title(1, 'Break the glass');
  const reason = el('textarea', { rows: 3 });
  const submit = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'Break the glass' });
  const notices = el('div');
  const form = el('form', { className: 'sc-form', noValidate: true }, notices, field('Reason', 'reason', reason, { required: true }), submit);
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    if (submit.disabled) return;
    busy(submit, async () => {
      const answer = await ask('start_emergency_access', { patient: patient.id, reason: reason.value });
      if (answer.value) {
        await then.started(answer.value);
        return;
      }
      if (answer.failed.kind === 'unknown') {
        await then.unknown(asAnswer(failureNotice(answer.failed, 'Not saved.')));
        return;
      }
      const fields = answer.failed.kind === 'refused' ? answer.failed.fields : {};
      showFields(form, fields);
      if (Object.keys(fields).length) {
        notices.replaceChildren();
        reason.focus();
        return;
      }
      // The answer to "Break the glass": it takes the focus, and isn't also announced.
      const why = asAnswer(failureNotice(answer.failed, 'Not saved.'));
      notices.replaceChildren(...(why ? [why] : []));
      if (!focusAnswer(notices)) submit.focus();
    });
  });
  place.replaceChildren(el('div', { className: 'sc-formcard sc-formcard--wide' }, heading,
    el('div', { className: 'sc-prose' }, el('p', { textContent: 'Not one of your patients.' }),
      el('ul', {}, el('li', { textContent: `Access is audited and lasts ${HOURS} hours.` }),
        el('li', { textContent: 'The patient can see this access in the portal.' }))),
    form));
  reason.focus();
}

// "Add to my patients" or "Remove from my patients". `changed` gets the server's answer; `failed` the answer to show
// and whether to ask for the chart again (not confirmed).
export function panelButton(patient, onPanel, changed, failed) {
  const control = button(onPanel ? 'Remove from my patients' : 'Add to my patients', () => busy(control, async () => {
    const answer = await ask('change_panel', { patient: patient.id, add: !onPanel });
    if (answer.value) {
      await changed(answer.value);
      return;
    }
    const why = failureNotice(answer.failed, 'Not saved.');
    if (why) await failed(asAnswer(why), answer.failed.kind === 'unknown');
  }));
  control.dataset.panelChange = '';
  return control;
}
