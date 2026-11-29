// The Quick text view: the clinic's phrases, the form that adds one, editing one, and the changes the server refused.
// Also what turns a shortcut typed in a draft into its phrase (expandTyped, used by charts/drafts.js and notes/editor.js).

import { actions, answerNotice, asAnswer, button, byId, el, field, focusAnswer, link, notice, stated, version } from './dom.js';
import { refresh } from './state.js';
import { invoke } from './tauri.js';

// ---- Answers (docs/brand: Notice) ---------------------------------------------------------------------------------
//
// Each save answers in the view: "Saved." in the place above the phrases (#phrases-answer), taking the focus, once the
// list is drawn again; a refusal in its form, with the cursor in the first field to fix; a failure (no server, or
// the Rust side's words) as "Not saved." and those words, in its form, taking the focus.

// The phrase command `command`, as { answer } or { problem } (the Rust side's words), never in the page's own alert.
async function ask(command, args) {
  try {
    return { answer: await invoke(command, args) };
  } catch (problem) {
    return { problem: String(problem) };
  }
}

const failed = (words, state = 'Not saved.') => asAnswer(stated(state, words, words === 'Offline.' ? 'warning' : 'danger'));

// The place for a form's answer: its first child.
function answerPlace(form) {
  let place = form.querySelector(':scope > .desktop-answer');
  if (!place) {
    place = el('div', { className: 'desktop-answer' });
    form.prepend(place);
  }
  return place;
}

// Says `answer` in `place`, taking the focus.
function say(place, answer) {
  place.replaceChildren(answer);
  focusAnswer(place);
}

// After a save the list is drawn again: "Saved." above it, taking the focus.
async function saved(words = 'Saved.') {
  await refresh();
  say(byId('phrases-answer'), answerNotice(words));
}

// A form the server refused: each field's message beside it, the notice above them, and the cursor in the first field
// to fix (or, with none to fix, on the notice).
function refused(form, problems) {
  showProblems(form, problems);
  const place = answerPlace(form);
  const fields = [...form.querySelectorAll('[data-for]')].map((each) => each.dataset.for);
  const unplaced = Object.entries(problems).filter(([name]) => !fields.includes(name)).map(([, words]) => words).join(' ');
  const first = form.querySelector('[aria-invalid="true"]');
  if (first) {
    place.replaceChildren(notice('Not saved.', unplaced || 'Fix the highlighted fields and try again.', 'danger'));
    first.focus();
  } else {
    say(place, failed(unplaced || 'Try again.'));
  }
}

function clearAnswers() {
  byId('phrases-answer').replaceChildren();
  for (const place of document.querySelectorAll('#phrases form > .desktop-answer')) place.replaceChildren();
}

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
  // The conflicts changed (a sync round, or a choice the person just made, whose answer is said after this): what was
  // said above the phrases is about how things stood before.
  byId('phrases-answer').replaceChildren();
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
  // Choosing answers above the phrases once the conflict is gone: "Saved." (mine kept), "Kept theirs." (nothing of the
  // person's was saved) or "Discarded.".
  const resolve = (keepMine, words = 'Saved.') => async () => {
    clearAnswers();
    const { problem } = await ask('resolve', { key: conflict.key, keepMine });
    if (problem != null) {
      say(byId('phrases-answer'), failed(problem));
      return;
    }
    await saved(words);
  };

  const content = conflict.canKeepMine
    ? [
        notice('Not saved.', 'Someone else changed this phrase.'),
        bothVersions(theirs, conflict),
        actions(button('Keep mine', resolve(true)), button('Keep theirs', resolve(false, 'Kept theirs.'))),
      ]
    : [
        notice('Not saved.', theirs
          ? `${theirs.shortcut} is already in use.`
          : conflict.message ?? 'The server refused this change.'),
        el('dl', { className: 'sc-versions' }, version('Mine (not saved)', ...phraseText(conflict))),
        actions(button('Discard mine', resolve(false, 'Discarded.'), 'sc-btn sc-btn--danger')),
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
  clearAnswers();
  const { answer, problem } = await ask('edit', { id, version, ...mine });
  if (problem != null) {
    // Not sent: the form (or the conflict) stays, with why above it.
    const form = li.querySelector('form') ?? showEditForm(li, id, version, mine);
    say(answerPlace(form), failed(problem));
    return;
  }
  switch (answer?.outcome) {
    case 'saved':
      await closeEdit(li, 'Saved.');
      break;
    case 'problems':
      refused(li.querySelector('form') ?? showEditForm(li, id, version, mine), answer.problems);
      break;
    case 'changedSince': {
      // As on the web page: nothing was saved, so show both versions and let the person choose. The notice answers
      // Save phrase, and takes the focus.
      const said = asAnswer(notice('Not saved.', 'Someone else changed this phrase.'));
      li.replaceChildren(
        el(
          'div',
          { className: 'sc-conflict' },
          said,
          bothVersions(answer.current, mine),
          actions(button('Keep mine', () => saveEdit(li, id, answer.current.version, mine)), button('Keep theirs', () => closeEdit(li, 'Kept theirs.'))),
        ),
      );
      said.focus();
      break;
    }
  }
}

// Closes the phrase's form, or its conflict, and draws the phrases again; with `words`, they answer above them.
async function closeEdit(li, words) {
  clearAnswers();
  delete li.dataset.editing;
  shownPhrases = '';
  if (words) await saved(words);
  else await refresh();
}

const addForm = byId('add-quick-text');
// Added, the form is empty again with the cursor in Shortcut for the next phrase, and the phrase is in the list.
addForm.addEventListener('submit', async (event) => {
  event.preventDefault();
  clearAnswers();
  const { answer, problem } = await ask('add', formValues(addForm));
  if (problem != null) {
    showProblems(addForm, {});
    say(answerPlace(addForm), failed(problem));
    return;
  }
  if (answer?.outcome !== 'saved') {
    refused(addForm, answer?.problems ?? {});
    return;
  }
  showProblems(addForm, {});
  addForm.reset();
  addForm.elements.shortcut.focus();
  await refresh();
});

// The view, for the registry (views.js). Each redraw brings the refused changes, then the phrases.
export const quickTextView = {
  id: 'phrases',
  // Chosen again, or anew: no answer is left from before.
  open: clearAnswers,
  render(view, signedIn) {
    renderConflicts(view.conflicts);
    renderPhrases(view.phrases, signedIn);
  },
};
