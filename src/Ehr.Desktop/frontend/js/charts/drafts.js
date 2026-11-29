// Drafts on the open chart: the draft box (with quick text), saving and editing a draft, and the saved drafts' list.

import { actions, button, byId, el, version } from '../dom.js';
import { expandTyped } from '../quick-text.js';
import { call } from '../tauri.js';
import { offlineAvailable, reopenChart, selectedPatient } from './state.js';

const draftForm = byId('clinical-draft');
let editingDraft = null;

// The box's label, "New draft" or "Edit draft", with its "(required)".
const labelDraft = (words) => byId('draft-label').replaceChildren(`${words} `, el('span', { textContent: '(required)' }));

export function resetDraftEditor() {
  editingDraft = null;
  draftForm.reset();
  labelDraft('New draft');
  byId('cancel-draft-edit').hidden = true;
}

byId('cancel-draft-edit').addEventListener('click', resetDraftEditor);

// The draft box's Save button, enabled again when a chart is cleared.
export function enableDraftSave() {
  draftForm.querySelector('button').disabled = false;
}

// Quick text as the draft is typed (quick-text.js's expandTyped, which the notes editor shares).
byId('draft-body').addEventListener('input', expandTyped);

export function renderDraft(patient, draft) {
  const labels = {
    synced: 'Synced',
    pending: 'Not sent',
    conflict: 'Not saved · Changed elsewhere',
    invalid: draft.problem ?? 'Not saved',
    // Signed as a sensitive note: its text was removed from this device, and it can't be edited here.
    withheld: 'Signed · Sensitive',
  };
  if (draft.state === 'withheld') return el('li', {}, el('p', { className: 'desktop-draft__state', textContent: labels.withheld }));
  const row = el('li', {}, el('p', { className: 'desktop-draft__state', textContent: labels[draft.state] }),
    el('pre', { className: 'desktop-draft__body', textContent: draft.body }));
  if (draft.state === 'synced' || draft.state === 'invalid') {
    row.append(button('Edit draft', () => {
      editingDraft = { id: draft.id, version: draft.version };
      draftForm.elements.body.value = draft.body;
      labelDraft('Edit draft');
      byId('cancel-draft-edit').hidden = false;
      draftForm.elements.body.focus();
    }, 'sc-btn sc-btn--compact'));
  }
  if (draft.state === 'conflict') {
    // Both versions side by side, in the words the phrases' conflicts use.
    const theirs = version('Theirs (saved)', el('pre', { className: 'desktop-draft__body', textContent: draft.theirs }));
    const mine = version('Mine (not saved)', row.querySelector('pre'));
    const choose = async (keepMine) => {
      const answer = await call('resolve_clinical', {
        patient, id: draft.id, version: draft.theirVersion, keepMine,
      });
      if (answer !== undefined && selectedPatient === patient) await reopenChart(patient);
    };
    row.append(el('dl', { className: 'sc-versions' }, theirs, mine),
      actions(button('Keep mine', () => choose(true)), button('Keep theirs', () => choose(false))));
  }
  return row;
}

draftForm.addEventListener('submit', async (event) => {
  event.preventDefault();
  const patient = selectedPatient;
  if (!offlineAvailable || !patient) return;
  const edit = editingDraft;
  const submit = draftForm.querySelector('button');
  submit.disabled = true;
  try {
    const args = { patient, body: draftForm.elements.body.value, ...edit };
    const answer = await call(edit ? 'edit_clinical' : 'save_clinical_draft', args);
    if (!offlineAvailable || selectedPatient !== patient || answer === undefined) return;
    resetDraftEditor();
    byId('offline-message').textContent = 'Draft saved.';
    await reopenChart(patient);
  } finally {
    submit.disabled = false;
    // Disabled while it saved, the button lost the focus: the box takes it, for the next draft, unless the person
    // moved it meanwhile. "Draft saved." is said by the status line.
    if (document.activeElement === document.body && !draftForm.closest('[hidden]')) draftForm.elements.body.focus();
  }
});
