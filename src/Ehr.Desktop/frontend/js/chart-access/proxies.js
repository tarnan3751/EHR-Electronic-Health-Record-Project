// "People who can see this record", a chart action: who can use the portal for this patient, as the web's page of
// that name shows them (Areas/Clinical/Pages/Patients/Proxies/Index.cshtml), giving access and removing it. Asked of the
// server each time it's shown; nothing is kept.

import { ask } from '../admin/common.js';
import { answerNotice, asAnswer, busy, button, cell, el, empty, failureNotice, field, focusAnswer, loading, muted, showFields, table, tag } from '../dom.js';
import { clinicDay } from '../time.js';
import { chartChanged } from '../chart-editing/flow.js';
import { draw, head, select, sheet } from './common.js';

const TITLE = 'People who can see this record';

const WHY_NOT = {
  'not-on-panel': 'To give or remove access, add this patient to My patients.',
  'needs-server': "Giving or removing access needs the clinic's server.",
};

export function openProxies(patient, screen) {
  return drawProxies(patient, screen, {});
}

// Draws the list, asking the server for it. `state.notice`: the answer to the person's action above it ("Access
// given."), which takes the focus.
async function drawProxies(patient, screen, state) {
  if (!screen.element.childElementCount) draw(screen, [...head(screen, TITLE), loading()], false);
  const { value: people, failed } = await ask('chart_proxies', { patient: patient.id });
  if (!people) {
    const why = failureNotice(failed, 'Not shown.', () => drawProxies(patient, screen, state));
    if (why) draw(screen, [...head(screen, TITLE), why]);
    return;
  }
  const again = (next) => drawProxies(patient, screen, next);
  const content = [...head(screen, TITLE)];
  if (state.notice) content.push(state.notice);
  content.push(grants(patient, screen, people, again));
  content.push(giveSheet(patient, screen, people, again));
  draw(screen, content);
}

function grants(patient, screen, people, again) {
  if (!people.grants.length) return empty('No one else has access.');
  const zone = people.clinicTimeZone;
  const rows = people.grants.map((grant) => {
    const status = grant.status === 'in-force'
      ? [tag('In force', 'success'), ' ', el('span', { textContent: `until ${clinicDay(grant.expiresAt, zone)}` })]
      : grant.status === 'removed'
        ? [tag('Removed'), ' ', el('span', { textContent: clinicDay(grant.revokedAt, zone) })]
        : [tag('Expired'), ' ', el('span', { textContent: clinicDay(grant.expiresAt, zone) })];
    const action = [];
    if (grant.status === 'in-force' && people.change === 'yes') {
      const remove = button('Remove access', () => busy(remove, () => removeAccess(patient, screen, grant, again)), 'sc-btn sc-btn--compact sc-btn--danger');
      remove.setAttribute('aria-label', `Remove access for ${grant.email}`);
      action.push(remove);
    }
    const row = el('tr', {},
      cell('', grant.email),
      cell('', grant.scopeLabel),
      cell('', grant.includeSensitive ? 'Shown' : 'Hidden'),
      cell('sc-table__fit', `${grant.byClinic ? 'By the clinic' : 'By the patient'}, ${clinicDay(grant.grantedAt, zone)}`),
      cell('sc-table__fit', ...status),
      cell('sc-table__actions', ...action));
    row.dataset.grant = grant.status === 'in-force' ? 'in-force' : 'ended';
    return row;
  });
  return table('', [['Person'], ['Can see'], ['Sensitive items'], ['Given', 'sc-table__fit'], ['Status', 'sc-table__fit'], ['', 'sc-table__actions']], rows);
}

// What a write that didn't happen, or may have, answers: "Not confirmed." with where to look, or how it didn't happen.
function notDone(patient, failed, check) {
  if (failed.kind === 'unknown') {
    chartChanged(patient.id);
    return answerNotice('Not confirmed.', check, 'warning');
  }
  return asAnswer(failureNotice(failed, 'Not saved.'));
}

async function removeAccess(patient, screen, grant, again) {
  const answer = await ask('chart_remove_access', { patient: patient.id, grant: grant.id });
  if (!screen.isOpen()) return;
  if (answer.value) {
    chartChanged(patient.id);
    await again({ notice: answerNotice(answer.value.message) });
    return;
  }
  // Not found: removed or ended since the list was read. Read again either way, so the list says what is so.
  const why = notDone(patient, answer.failed, 'Check the list before removing access again.');
  if (why) await again({ notice: why });
}

// "Give access": the form, or why it isn't offered, in the page's words.
function giveSheet(patient, screen, people, again) {
  if (people.change !== 'yes') return sheet('Give access', muted(WHY_NOT[people.change] ?? WHY_NOT['needs-server']));
  const email = el('input', { type: 'email', autocomplete: 'off', maxLength: 254 });
  const scope = select(people.scopes.map((s) => [s.value, s.label]), 'record');
  const days = select(people.durations.map((d) => [d.days, d.label]), 90);
  const submit = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'Give access' });
  const notices = el('div');
  const form = el('form', { className: 'sc-form', noValidate: true }, notices,
    field('Email', 'email', email, { required: true }), field('Can see', 'scope', scope), field('For', 'days', days),
    el('div', { className: 'sc-actions' }, submit));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const answer = await busy(submit, () => ask('chart_give_access', {
      patient: patient.id, email: email.value, scope: scope.value, days: Number(days.value),
    }));
    if (!screen.isOpen()) return;
    if (answer.value) {
      chartChanged(patient.id);
      await again({ notice: answerNotice(answer.value.message) });
      return;
    }
    const fields = answer.failed.kind === 'refused' ? answer.failed.fields : {};
    const rest = showFields(form, fields);
    if (Object.keys(fields).length) {
      // The page's notice above the form, and each field's words beside it.
      notices.replaceChildren(failureNotice({ ...answer.failed, words: rest || 'Fix the highlighted fields and try again.' }, 'Not saved.'));
      (form.querySelector('[aria-invalid="true"]') ?? email).focus();
      return;
    }
    const why = notDone(patient, answer.failed, 'Check the list before giving access again.');
    if (!why) return;
    if (answer.failed.kind === 'unknown') {
      await again({ notice: why });
      return;
    }
    notices.replaceChildren(why);
    focusAnswer(notices);
  });
  return sheet('Give access', form);
}
