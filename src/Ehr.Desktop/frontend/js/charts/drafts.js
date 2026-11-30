// Drafts on the open chart: the draft box (with quick text), saving and editing a draft, and the saved drafts' list.

import { actions, answerNotice, asAnswer, button, byId, el, focusAnswer, notice, showFields, stated, version } from '../dom.js';
import { expandTyped } from '../quick-text.js';
import { invoke } from '../tauri.js';
import { offlineAvailable, reopenChart, selectedPatient } from './state.js';

const draftForm = byId('clinical-draft');
let editingDraft = null;

// The box's label, "New draft" or "Edit draft", with its "(required)".
const labelDraft = (words) => byId('draft-label').replaceChildren(`${words} `, el('span', { textContent: '(required)' }));

// The answer to Save draft or to a conflict's choice, beside the draft box, taking the focus (docs/brand: Notice):
// "Draft saved.", "Saved." or "Kept theirs.", or "Not saved." and the Rust side's words ("Not saved. Offline."). The
// command's words are said here once, not in the page's own alert as well. It goes as the person takes the next action
// here (clearAnswer).
const answerPlace = byId('draft-answer');

function answer(shown) {
  answerPlace.replaceChildren(shown);
  focusAnswer(answerPlace);
}

const clearAnswer = () => answerPlace.replaceChildren();

async function ask(command, args) {
  try {
    return { done: true, value: await invoke(command, args) };
  } catch (problem) {
    const words = String(problem);
    return { done: false, notice: asAnswer(stated('Not saved.', words, words === 'Offline.' ? 'warning' : 'danger')) };
  }
}

export function resetDraftEditor() {
  clearAnswer();
  showFields(draftForm, {});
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
      clearAnswer();
      showFields(draftForm, {});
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
      clearAnswer();
      const asked = await ask('resolve_clinical', { patient, id: draft.id, version: draft.theirVersion, keepMine });
      if (selectedPatient !== patient) return;
      if (asked.done) await reopenChart(patient);
      // "Keep theirs" saves nothing of the person's: what they had is gone, and the answer says so.
      answer(asked.done ? answerNotice(keepMine ? 'Saved.' : 'Kept theirs.') : asked.notice);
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
  clearAnswer();
  // The page checks the box itself (the form is novalidate: WebKitGTK draws no bubble): the message under it, the notice
  // beside the form, and the cursor in the box (docs/brand: the staff form's words).
  if (!draftForm.elements.body.value) {
    showFields(draftForm, { body: ['Draft is required.'] });
    answerPlace.replaceChildren(notice('Not saved.', 'Fix the highlighted fields and try again.', 'danger'));
    draftForm.elements.body.focus();
    return;
  }
  showFields(draftForm, {});
  const edit = editingDraft;
  const submit = draftForm.querySelector('button');
  submit.disabled = true;
  let asked;
  try {
    const args = { patient, body: draftForm.elements.body.value, ...edit };
    asked = await ask(edit ? 'edit_clinical' : 'save_clinical_draft', args);
  } finally {
    submit.disabled = false;
  }
  if (!offlineAvailable || selectedPatient !== patient) return;
  if (!asked.done) {
    // What was typed stays in the box, to try again.
    answer(asked.notice);
    return;
  }
  resetDraftEditor();
  await reopenChart(patient);
  answer(answerNotice('Draft saved.'));
});
