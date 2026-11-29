// Drafts on the open chart: the draft box (with quick text), saving and editing a draft, and the saved drafts' list.

import { actions, button, byId, el, version } from '../dom.js';
import { currentPhrases, expansion } from '../quick-text.js';
import { call } from '../tauri.js';
import { offlineAvailable, reopenChart, selectedPatient } from './state.js';

const draftForm = byId('clinical-draft');
let editingDraft = null;

export function resetDraftEditor() {
  editingDraft = null;
  draftForm.reset();
  byId('draft-label').textContent = 'New draft';
  byId('cancel-draft-edit').hidden = true;
}

byId('cancel-draft-edit').addEventListener('click', resetDraftEditor);

// The draft box's Save button, enabled again when a chart is cleared.
export function enableDraftSave() {
  draftForm.querySelector('button').disabled = false;
}

// Only what was typed is expanded: never pasted text, a deletion or an undo. The phrase goes in as typing does where
// the web view lets it, so undo still works in the box afterwards: put in directly, the phrase left undo doing nothing
// there, for it or for anything typed before it. How far one undo goes is the web view's own choice: WebKitGTK's takes
// the phrase together with the words typed before it; Chromium's, in the web app, brings the shortcut back. Putting the
// phrase in calls this listener again, which waits. The web app's note editor does the same
// (src/Ehr.Design/wwwroot/js/note-editor.js).
let expanding = false;
byId('draft-body').addEventListener('input', (event) => {
  if (expanding || event.isComposing || (event.inputType !== 'insertText' && event.inputType !== 'insertLineBreak')) return;
  const box = event.target;
  // execCommand types into whatever has the focus, so only into the box it was typed in.
  if (document.activeElement !== box || box.selectionStart !== box.selectionEnd) return;
  const found = expansion(box.value, box.selectionStart, currentPhrases());
  if (!found) return;
  expanding = true;
  try {
    box.setSelectionRange(found.start, found.end);
    if (!document.execCommand('insertText', false, found.body)) box.setRangeText(found.body, found.start, found.end);
  } finally {
    expanding = false;
  }
  const after = found.start + found.body.length + 1;
  box.setSelectionRange(after, after);
});

export function renderDraft(patient, draft) {
  const labels = {
    synced: 'Synced',
    pending: 'Pending sync',
    conflict: 'Not saved · Changed on the server',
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
      byId('draft-label').textContent = 'Edit draft';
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
  }
});
