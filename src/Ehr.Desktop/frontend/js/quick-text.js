// The Quick text view: the clinic's phrases, the form that adds one, editing one, and the changes the server refused.
// Also what turns a shortcut typed in a draft into its phrase (expandTyped, used by charts/drafts.js and notes/editor.js).

import { actions, button, byId, el, field, link, notice, version } from './dom.js';
import { refresh } from './state.js';
import { call } from './tauri.js';

function phraseText(phrase) {
  return [
    el('span', { className: 'sc-quicktext__shortcut', textContent: phrase.shortcut }),
    ' ',
    el('span', { className: 'sc-quicktext__body', textContent: phrase.body }),
  ];
}

// Both versions side by side; nothing is merged silently (docs/brand).
function bothVersions(theirs, mine) {
  return el('dl', { className: 'sc-versions' }, version('Theirs (saved)', ...phraseText(theirs)), version('Mine (not saved)', ...phraseText(mine)));
}

// Changes the server refused, for the person to choose. Redrawn only when they change.
let shownConflicts = '';

function renderConflicts(conflicts) {
  const json = JSON.stringify(conflicts);
  if (json === shownConflicts) return;
  shownConflicts = json;
  byId('conflicts').hidden = conflicts.length === 0;
  // How many, beside the view's link, as the web app's Inbox shows its count.
  const count = byId('conflict-count');
  count.hidden = conflicts.length === 0;
  count.replaceChildren(
    el('span', { className: 'sc-visually-hidden', textContent: ', ' }),
    String(conflicts.length),
    el('span', { className: 'sc-visually-hidden', textContent: ' not saved' }),
  );
  byId('conflict-list').replaceChildren(...conflicts.map(conflictItem));
}

function conflictItem(conflict) {
  const { theirs } = conflict;
  const resolve = (keepMine) => async () => {
    await call('resolve', { key: conflict.key, keepMine });
    await refresh();
  };

  const content = conflict.canKeepMine
    ? [
        notice('Not saved.', 'Someone else changed this phrase.'),
        bothVersions(theirs, conflict),
        actions(button('Keep mine', resolve(true)), button('Keep theirs', resolve(false))),
      ]
    : [
        notice('Not saved.', theirs
          ? `${theirs.shortcut} is already in use.`
          : conflict.message ?? 'The server refused this change.'),
        el('dl', { className: 'sc-versions' }, version('Mine (not saved)', ...phraseText(conflict))),
        actions(button('Discard mine', resolve(false), 'sc-btn sc-btn--danger')),
      ];
  return el('li', {}, el('div', { className: 'sc-conflict' }, ...content));
}

// The phrases. Redrawn only when they change; a phrase being edited keeps its form and what's typed in it. Signed
// out, they can't be changed, since a change has to be sent under someone's session: no Edit buttons, no open forms.
let shownPhrases = '';
// The phrases as last given, for a shortcut typed in a draft (expansion, below).
let phrasesNow = [];

export function currentPhrases() {
  return phrasesNow;
}

function renderPhrases(phrases, signedIn) {
  phrasesNow = phrases;
  const json = JSON.stringify({ phrases, signedIn });
  if (json === shownPhrases) return;
  shownPhrases = json;

  const list = byId('quick-texts');
  const editing = new Map(
    signedIn ? [...list.querySelectorAll(':scope > li[data-editing]')].map((li) => [li.dataset.id, li]) : [],
  );
  const focused = list.contains(document.activeElement) ? document.activeElement : null;
  list.replaceChildren(...phrases.map((phrase) => editing.get(phrase.id) ?? phraseItem(phrase, signedIn)));
  // An empty list is one muted line under the form, inside the panel (as a chart panel says it), not an item of it.
  list.hidden = !phrases.length;
  byId('no-phrases').hidden = phrases.length > 0;
  focused?.focus();
}

// Quick text in a draft: a shortcut typed as a word of its own, then a space or a new line, becomes its phrase.
// `caret` is just after that space. Shortcuts are stored in lowercase, so .NAD is .nad (src-tauri/src/rules.rs).
// Gives where the shortcut is and the phrase to put there, its line breaks as a text box holds them (one character,
// not "\r\n"), or nothing. The word is found by stepping back from the caret: a search of everything before it took
// longer the longer the text ran without a space.
export function expansion(text, caret, phrases) {
  if (caret < 2 || !/\s/.test(text[caret - 1])) return null;
  const end = caret - 1;
  let start = end;
  while (start > 0 && !/\s/.test(text[start - 1])) start--;
  if (start === end) return null;
  const word = text.slice(start, end).toLowerCase();
  const phrase = phrases.find(({ shortcut }) => shortcut === word);
  return phrase ? { start, end, body: phrase.body.replace(/\r\n?/g, '\n') } : null;
}

// Only what was typed is expanded: never pasted text, a deletion or an undo. The phrase goes in as typing does where
// the web view lets it, so undo still works in the box afterwards: put in directly, the phrase left undo doing nothing
// there, for it or for anything typed before it. How far one undo goes is the web view's own choice: WebKitGTK's takes
// the phrase together with the words typed before it; Chromium's, in the web app, brings the shortcut back. Putting the
// phrase in calls this listener again, which waits. The web app's note editor does the same
// (src/Ehr.Design/wwwroot/js/note-editor.js). An `input` listener for a text box: the offline draft box
// (charts/drafts.js) and each section of the notes editor (notes/editor.js).
let expanding = false;

export function expandTyped(event) {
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
}

function phraseItem(phrase, signedIn) {
  const li = el('li', {}, ...phraseText(phrase));
  li.dataset.id = phrase.id;
  if (phrase.pending) li.append(el('span', { className: 'sc-tag sc-tag--warning sc-quicktext__pending', textContent: 'Not sent' }));
  if (signedIn) {
    // Read with the phrase it edits, "Edit .nad", as the web's is.
    const edit = button('Edit', () => {
      li.dataset.editing = '';
      showEditForm(li, phrase.id, phrase.version, phrase);
    }, 'sc-btn sc-btn--compact');
    edit.setAttribute('aria-label', `Edit ${phrase.shortcut}`);
    li.append(edit);
  }
  return li;
}

// The form's buttons go in its last element, the row of actions.
function phraseForm(values, submitLabel) {
  return el(
    'form',
    { className: 'sc-quicktext-form' },
    field('Shortcut', 'shortcut', el('input', { className: 'sc-field__input sc-field__input--mono', autocomplete: 'off', value: values.shortcut })),
    field('Text', 'body', el('textarea', { className: 'sc-field__input', rows: 2, value: values.body })),
    actions(el('button', { className: 'sc-btn', textContent: submitLabel })),
  );
}

function formValues(form) {
  return { shortcut: form.elements.shortcut.value, body: form.elements.body.value };
}

function showProblems(form, problems) {
  for (const span of form.querySelectorAll('[data-for]')) {
    const problem = problems[span.dataset.for] ?? '';
    span.textContent = problem;
    const control = form.elements[span.dataset.for];
    if (problem) control?.setAttribute('aria-invalid', 'true');
    else control?.removeAttribute('aria-invalid');
  }
}

// `version` is the phrase as the person saw it when they began; the save is refused if it has changed since.
function showEditForm(li, id, version, values) {
  const form = phraseForm(values, 'Save phrase');
  form.lastElementChild.append(link('Cancel', () => closeEdit(li)));
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    saveEdit(li, id, version, formValues(form));
  });
  li.replaceChildren(form);
  form.elements.shortcut.focus();
  return form;
}

async function saveEdit(li, id, version, mine) {
  const answer = await call('edit', { id, version, ...mine });
  switch (answer?.outcome) {
    case 'saved':
      closeEdit(li);
      break;
    case 'problems':
      showProblems(li.querySelector('form') ?? showEditForm(li, id, version, mine), answer.problems);
      break;
    case 'changedSince':
      // As on the web page: nothing was saved, so show both versions and let the person choose.
      li.replaceChildren(
        el(
          'div',
          { className: 'sc-conflict' },
          notice('Not saved.', 'Someone else changed this phrase.'),
          bothVersions(answer.current, mine),
          actions(button('Keep mine', () => saveEdit(li, id, answer.current.version, mine)), button('Keep theirs', () => closeEdit(li))),
        ),
      );
      break;
  }
}

function closeEdit(li) {
  delete li.dataset.editing;
  shownPhrases = '';
  refresh();
}

const addForm = byId('add-quick-text');
addForm.addEventListener('submit', async (event) => {
  event.preventDefault();
  const answer = await call('add', formValues(addForm));
  if (!answer) return;
  showProblems(addForm, answer.problems ?? {});
  if (answer.outcome === 'saved') {
    addForm.reset();
    addForm.elements.shortcut.focus();
    await refresh();
  }
});

// The view, for the registry (views.js). Each redraw brings the refused changes, then the phrases.
export const quickTextView = {
  id: 'phrases',
  render(view, signedIn) {
    renderConflicts(view.conflicts);
    renderPhrases(view.phrases, signedIn);
  },
};
