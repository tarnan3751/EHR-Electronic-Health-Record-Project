// The note editor, online: a draft as the web's Edit page opens it, its four sections saved on the server as the
// clinician types (src/Ehr.Design/wwwroot/js/note-editor.js does the same on the web), with the visit type's prompts,
// the vital signs for Objective, quick text in each section, "Sign note…", which saves, checks the draft for signing and
// opens the sign screen (notes.js), and "Resume dictation review" for a dictation waiting on it (review.js). The editor
// keeps nothing on this computer: the text is in the page and on the server. (The background draft sync does keep the
// text of a patient's drafts for the offline charts it downloaded, these included, as it always has; that is the offline
// charts', not this editor's.) The offline draft box in Offline charts is another thing, unchanged; a draft it last
// saved opens here with all its text in Subjective, as on the web.
//
// Text typed and not saved never leaves the screen without a word: leaving waits for it to be saved and, when it can't
// be, asks: Stay, or Leave without saving (the navigator's guard, which the chart's own ways out ask too). A save the lock stopped is
// checked again once it opens; one never confirmed, at once: the draft read again, and its version taken when it holds
// what was sent.
//
// While what is typed isn't saved (typed and not yet sent, or a save that failed), the editor says so to the rest of the
// window, so the foot line doesn't say everything was sent: a `swiftchart:unsaved` event on the document, its detail
// `{ unsaved }`, sent each time that changes, and `unsaved: false` on every way the editor ends (saved, left without
// saving, discarded, closed, signed out). Imports only what is after it in main.js's list.

import { ask } from '../admin/common.js';
import { actions, asAnswer, asLive, busy, button, el, failureNotice, focusAnswer, link, notice, setText, tag, title, version as versionOf } from '../dom.js';
import { holdLock } from '../charts/recording.js';
import { signingOut } from '../patients/parts.js';
import { expandTyped } from '../quick-text.js';
import { locked } from '../state.js';

// The last save of each draft from an editor that closed, while it is on its way: opening the draft again waits for it.
const flushing = new Map();

// Whether the editor shown holds text not saved, as last said to the window (swiftchart:unsaved): said only when it
// changes.
let unsavedSaid = false;

function sayUnsaved(unsaved) {
  if (unsaved === unsavedSaid) return;
  unsavedSaid = unsaved;
  document.dispatchEvent(new CustomEvent('swiftchart:unsaved', { detail: { unsaved } }));
}

// The first wait before a failed save is tried again by itself, and the longest.
const RETRY_FIRST = 3000;
const RETRY_MOST = 60000;

const SECTIONS = [['Subjective', 'subjective', 7], ['Objective', 'objective', 5], ['Assessment', 'assessment', 5], ['Plan', 'plan', 5]];

// The editor for `draftId`, in the notes screens' navigator. `openSign()` opens the sign screen once "Sign note…" finds
// nothing in the way; `openDiscard()` the screen that discards it; `sectionsOf` draws a draft as saved (notes.js).
export function editorScreen(nav, draftId, { openSign, openDiscard, openReview, sectionsOf }) {
  return async (holder, extra) => {
    // The editor this replaces registers its last save as it leaves the page (its observer, a moment later): waited for
    // after that moment, so the draft is never read while that save is on its way.
    await new Promise((resolve) => setTimeout(resolve));
    await flushing.get(draftId);
    if (!nav.isOpen()) return;
    const answer = await ask('notes_editor', { patient: nav.patient.id, draftId });
    holder.append(nav.backLink('Back to notes'), title(2, 'Clinical note', tag('Draft · unsigned', 'warning')));
    // What was just done (a review finished), or a warning about it: the answer, which takes the focus (notes.js).
    // Each goes once the person edits, saves or signs (editorForm's `answered`), as any answer goes with the next action.
    const answers = [];
    if (extra.done) answers.push(asAnswer(notice(extra.done, '', 'success')));
    if (extra.warning) answers.push(asAnswer(extra.warning));
    // A dictation whose start wasn't confirmed (dictation(), below): with one waiting on the draft as read now, it may
    // have started, and that is said above it (as it is when the draft couldn't be read); with none, it didn't, and the
    // answer goes with the dictation control.
    const startUnconfirmed = extra.dictationStart != null && (!answer.value || answer.value.dictationWaiting);
    if (startUnconfirmed) answers.push(asAnswer(notice('Not confirmed.', extra.dictationStart, 'warning')));
    holder.append(...answers);
    if (answer.failed) {
      // Asked under the lock: drawn again once it opens.
      if (answer.failed.kind === 'stopped') afterUnlock(nav, () => nav.redraw({}));
      const shown = failureNotice(answer.failed, 'Not shown.', () => nav.redraw());
      if (shown) holder.append(shown);
      return;
    }
    const draft = answer.value;
    nav.zone = draft.clinicTimeZone;
    const notStarted = extra.dictationStart != null && !startUnconfirmed ? extra.dictationStart : null;
    // With the clinic's server out of reach, the draft as last saved, and no editor: nothing could be saved.
    if (!draft.canWrite) {
      if (notStarted != null) holder.append(asAnswer(notice('Dictation not started.', notStartedWords(notStarted), 'warning')));
      holder.append(notice('Read-only.', 'Saving needs the clinic\'s server.', 'warning'), sectionsOf(draft.saved));
      return;
    }
    // A dictation waiting on the draft: its review, from here.
    if (draft.dictationWaiting) {
      const waiting = notice('Dictation not reviewed.', '', 'warning');
      if (draft.activeReviewId) waiting.append(' ', link('Resume dictation review', () => openReview(draft.activeReviewId)));
      holder.append(waiting);
    }
    if (draft.waitingProposals > 0) {
      const one = draft.waitingProposals === 1;
      holder.append(notice('Awaiting review.', `${one ? 'An order or allergy' : `${draft.waitingProposals} orders or allergies`} proposed from dictation.`, 'warning'));
    }
    if (draft.origin === 'history') {
      holder.append(notice('Check before signing.', 'The History is in Subjective. Move today\'s vital signs, examination findings and reviewed results to Objective.', 'warning'));
    } else if (draft.origin === 'body') {
      holder.append(notice('Check before signing.', 'All the text from the desktop app is in Subjective. Sort it into the four sections.', 'warning'));
    }
    const answered = () => {
      for (const each of answers.splice(0)) each.remove();
    };
    holder.append(editorForm(nav, draft, { openSign, openDiscard, openReview, sectionsOf, notStarted, answered }));
  };
}

// What a dictation's start that wasn't confirmed says once the draft, read again, has no dictation waiting: it didn't
// start, in the server's words ("Dictation isn't available right now."). Rust's sentence for an unconfirmed write asks
// the person to check, which the read just did: then only "Try again.".
const UNCONFIRMED = 'Check whether the change was saved before trying again.';
const notStartedWords = (words) => (!words || words === UNCONFIRMED ? 'Try again.' : words);

function editorForm(nav, draft, { openSign, openDiscard, openReview, sectionsOf, notStarted = null, answered = () => {} }) {
  const form = el('form', { className: 'sc-form sc-form--wide sc-editor', noValidate: true });
  // What is said above the sections: the way-out choice, then the save's notice, then Dictate, spaced as a stack. The
  // notice is a passive update (announced) while saving goes on by itself, and the answer (focused, by "Sign note…")
  // while "Sign note…" waits for its save: `answering`.
  const top = el('div', { className: 'sc-stack' });
  const errors = el('div', { hidden: true });
  top.append(errors);
  let answering = false;
  // The autosave's state ("Saving…", "Saved", "Unsaved changes", "Not saved"): passive, never focused.
  const status = el('p', { className: 'sc-status' });
  status.setAttribute('role', 'status');
  status.setAttribute('aria-live', 'polite');

  // The visit type: guidance shown under each section, saved with the draft, never put in the note.
  const visitType = el('select', { className: 'sc-field__input', id: `note-visit-type-${draft.id}`, name: 'noteTemplateCode' },
    el('option', { value: '', textContent: 'No visit type' }),
    ...draft.visitTypes.map((type) => el('option', { value: type.code, textContent: type.title, selected: type.code === draft.noteTemplateCode })));
  form.append(top, el('div', { className: 'sc-field' },
    el('label', { className: 'sc-field__label', htmlFor: visitType.id, textContent: 'Visit type' }), visitType));

  const areas = {};
  const prompts = {};
  // Each section's messages ("Assessment is required."), under its box, as a form's field errors are.
  const fieldErrors = {};
  for (const [name, key, rows] of SECTIONS) {
    const id = `note-${key}-${draft.id}`;
    const definition = el('p', { className: 'sc-field__hint', id: `${id}-definition`, textContent: draft.definitions[name] ?? '' });
    const prompt = el('p', { className: 'sc-field__hint', id: `${id}-prompt`, hidden: true });
    const area = el('textarea', { className: 'sc-field__input', id, name: key, rows, value: draft[key] });
    const error = el('p', { className: 'sc-field__error', id: `${id}-error` });
    area.setAttribute('aria-describedby', `${definition.id} ${prompt.id} ${error.id}`);
    area.addEventListener('input', expandTyped);
    areas[key] = area;
    prompts[key] = prompt;
    fieldErrors[key] = error;
    const field = el('div', { className: 'sc-field sc-field--wide' }, el('label', { className: 'sc-field__label', htmlFor: id, textContent: name }), definition, prompt, area, error);
    if (key === 'objective') field.append(...vitalsHelper(nav, draft, area));
    form.append(field);
  }
  const showPrompts = () => {
    const chosen = draft.visitTypes.find((type) => type.code === visitType.value);
    for (const [, key] of SECTIONS) {
      prompts[key].textContent = chosen ? chosen[key] : '';
      prompts[key].hidden = !chosen;
    }
  };
  showPrompts();

  const saveButton = el('button', { type: 'button', className: 'sc-btn', textContent: 'Save draft' });
  const signButton = el('button', { type: 'button', className: 'sc-btn sc-btn--primary', textContent: 'Sign note…' });
  const discardButton = el('button', { type: 'button', className: 'sc-btn sc-btn--quiet', textContent: 'Discard draft…' });
  form.append(el('div', { className: 'sc-actions' }, saveButton, signButton, discardButton, status));
  // "Dictate into this draft", as on the web, while no dictation waits on it.
  const dictated = draft.dictationWaiting ? null : dictation(nav, draft, { saveFirst: async () => {
    if (pending) await pending;
    if (revision !== savedRevision) await save(false);
    return revision === savedRevision ? version : null;
  }, closedNow: () => closed, openReview, setReadOnly, notStarted });
  if (dictated) top.append(dictated.element);

  // As the web editor: each change saved 750 ms after typing stops, one save at a time, each with the version the one
  // before had acknowledged; a refusal for the version (or a draft gone) stops saving until the clinician acts; a save
  // never confirmed is said, and not sent again unprompted.
  let version = draft.version;
  let revision = 0;
  let savedRevision = 0;
  let timer = null;
  let pending = null;
  let reviewing = false;
  let conflict = false;
  let closed = false;
  let dictating = false;
  // The section the person was last in, for the focus once a notice they acted on goes.
  let lastArea = null;
  // A save that failed with the server away is tried again by itself, a few seconds on, then longer (retryIn).
  let retryTimer = null;
  let retryIn = RETRY_FIRST;
  // Left without saving (the choice below): what was typed since the last save is not sent.
  let abandoned = false;
  // The status line, and with it whether the window is told that what is typed isn't saved: every change of the two
  // counters, of a choice to leave without saving, or of the editor closing goes through here or through closing.
  const setStatus = (text) => {
    setText(status, text);
    sayUnsaved(!closed && !abandoned && revision !== savedRevision);
  };
  // The save's notice above the sections (one at a time), or none: announced, or, while "Sign note…" waits, the answer.
  // The same words again (a save tried again by itself) leave the notice shown as it is, so it isn't announced again and
  // keeps the focus if it has it; under "Sign note…" it becomes the answer.
  let noticeWords = '';
  const showNotice = (shown, tone = 'danger') => {
    const words = shown?.textContent ?? '';
    if (words && words === noticeWords && errors.firstElementChild) {
      if (answering) asAnswer(errors.firstElementChild);
      return;
    }
    noticeWords = words;
    if (shown) {
      if (answering) asAnswer(shown);
      else if (!shown.matches('[role]') && !shown.querySelector('[role]')) asLive(shown, tone);
    }
    errors.replaceChildren(...(shown ? [shown] : []));
    errors.hidden = !shown;
  };
  // What holds a save or the signature: each message beside its section (its words start with the section's name, or
  // `fields` names it), the section marked; and the notice, "<state> Fix the highlighted fields and try again.", or the
  // words that belong to no section. None: nothing said, no section marked.
  const showProblems = (state, problems, fields = {}) => {
    const placed = {};
    const rest = [];
    for (const problem of problems) {
      const section = SECTIONS.find(([name]) => problem.startsWith(`${name} `));
      if (section) (placed[section[1]] ??= []).push(problem);
      else rest.push(problem);
    }
    for (const [name, messages] of Object.entries(fields)) {
      if (areas[name]) (placed[name] ??= []).push(...messages);
      else rest.push(...messages);
    }
    for (const [, key] of SECTIONS) {
      fieldErrors[key].textContent = (placed[key] ?? []).join(' ');
      if (placed[key]) areas[key].setAttribute('aria-invalid', 'true');
      else areas[key].removeAttribute('aria-invalid');
    }
    if (!rest.length && !Object.keys(placed).length) return showNotice(null);
    showNotice(notice(state, rest.length ? rest.join(' ') : 'Fix the highlighted fields and try again.', 'danger'));
  };
  const clearProblems = () => showProblems('', []);
  // The first section to fix, for the cursor.
  const firstInvalid = () => SECTIONS.map(([, key]) => areas[key]).find((area) => area.getAttribute('aria-invalid') === 'true');
  const written = () => ({
    subjective: areas.subjective.value, objective: areas.objective.value, assessment: areas.assessment.value, plan: areas.plan.value,
    noteTemplateCode: visitType.value || null,
  });
  const schedule = () => {
    clearTimeout(timer);
    if (closed || abandoned || conflict || reviewing || revision === savedRevision) return;
    // Under the lock nothing is sent: it waits, as typed, until the lock opens.
    timer = setTimeout(() => (locked ? schedule() : void save(false)), 750);
  };

  // A save from the editor on screen; never once it has closed.
  async function save(review) {
    if (closed) return null;
    return send(review);
  }

  async function send(review) {
    clearTimeout(timer);
    if (pending) {
      await pending;
      if (!review) { schedule(); return null; }
    }
    if (!review && revision === savedRevision) return null;
    const sentRevision = revision;
    const sent = written();
    setStatus('Saving…');
    const operation = (async () => {
      const done = await ask('notes_save', { patient: nav.patient.id, draftId: draft.id, version, written: sent, review });
      if (done.value) {
        version = done.value.version;
        savedRevision = sentRevision;
        retryIn = RETRY_FIRST;
        showProblems(review ? 'Not signed.' : 'Not saved.', done.value.problems);
        setStatus(revision === savedRevision ? 'Saved' : 'Unsaved changes');
        return done.value;
      }
      const failed = done.failed;
      setStatus('Not saved');
      if (failed.kind === 'stopped') {
        // Locked, or the sign-in over, before the answer: it may have been applied. Checked again once the lock opens.
        afterUnlock(nav, () => resync(sent, sentRevision), () => closed);
      } else if (failed.kind === 'refused' && /changed elsewhere/.test(failed.words)) {
        conflict = true;
        showConflict();
      } else if (failed.kind === 'refused') {
        conflict = /isn't available|is signed/.test(failed.words);
        if (Object.values(failed.fields ?? {}).flat().length) showProblems('Not saved.', [], failed.fields);
        else showNotice(failureNotice(failed, 'Not saved.'));
      } else if (failed.kind === 'unknown') {
        showNotice(notice('Not confirmed.', 'Checking the saved draft…', 'warning'), 'warning');
        await resync(sent, sentRevision);
      } else {
        showNotice(failureNotice(failed, 'Not saved.'));
        // The server away (or answering with a problem): tried again by itself, quietly, until it lands.
        retryLater();
      }
      return null;
    })();
    pending = operation;
    const result = await operation;
    pending = null;
    if (savedRevision === sentRevision && revision !== savedRevision) schedule();
    return result;
  }

  // The save tried again by itself after `retryIn`, which doubles each time up to RETRY_MOST; never after a conflict or a
  // refusal (they wait for the person), under the lock (it waits for the lock to open), or once the editor has closed
  // or been left without saving. Typing or Save draft meanwhile sends at once, as ever.
  function retryLater() {
    clearTimeout(retryTimer);
    const wait = retryIn;
    retryIn = Math.min(retryIn * 2, RETRY_MOST);
    retryTimer = setTimeout(function again() {
      if (closed || abandoned || conflict || revision === savedRevision) return;
      if (locked || reviewing || dictating || pending) {
        retryTimer = setTimeout(again, RETRY_FIRST);
        return;
      }
      void save(false);
    }, wait);
  }

  // After a save that may have been applied: the draft read again. Holding what was sent, the save landed and its
  // version is taken; at the version this editor had, nothing landed, and what is typed is saved; anything else was
  // saved elsewhere, a conflict, the text kept here.
  async function resync(sent, sentRevision) {
    if (closed) return;
    const fresh = await ask('notes_editor', { patient: nav.patient.id, draftId: draft.id });
    if (!fresh.value) {
      if (fresh.failed.kind === 'stopped') afterUnlock(nav, () => resync(sent, sentRevision), () => closed);
      else showNotice(notice('Not confirmed.', 'Select Save draft to try again.', 'warning'), 'warning');
      return;
    }
    const now = fresh.value;
    const holds = ['subjective', 'objective', 'assessment', 'plan'].every((key) => now[key] === sent[key])
      && (now.noteTemplateCode ?? null) === (sent.noteTemplateCode ?? null);
    if (holds) {
      version = now.version;
      savedRevision = Math.max(savedRevision, sentRevision);
    } else if (now.version !== version) {
      conflict = true;
      setStatus('Not saved');
      showConflict();
      return;
    }
    showNotice(null);
    setStatus(revision === savedRevision ? 'Saved' : 'Unsaved changes');
    schedule();
  }

  // Saved elsewhere since this editor opened it: the text typed here stays, and nothing is saved over the other until the
  // clinician chooses (docs/brand: a conflict shows both versions side by side, never merged silently). "Compare
  // versions" reads the saved draft and shows it beside what is typed here, and adopts nothing; then "Keep mine" saves
  // what is here at the version just shown, and "Keep theirs" puts the saved draft in the editor, dropping what was typed
  // here. Either way the notice goes and the cursor is back in the section the person was in.
  function showConflict() {
    const compared = el('div');
    const compare = button('Compare versions', async () => {
      const fresh = await busy(compare, () => ask('notes_editor', { patient: nav.patient.id, draftId: draft.id }));
      if (closed || !compare.isConnected) return;
      if (!fresh.value) {
        compared.replaceChildren(asAnswer(failureNotice(fresh.failed, 'Not shown.')) ?? '');
        focusAnswer(compared);
        return;
      }
      const theirs = fresh.value;
      const keepMine = button('Keep mine', async () => {
        version = theirs.version;
        conflict = false;
        revision++;
        // The buttons go with the notice: the focus goes back to the section the person was in.
        (lastArea ?? areas.subjective).focus();
        showNotice(null);
        await save(false);
      });
      const keepTheirs = button('Keep theirs', () => {
        for (const [, key] of SECTIONS) areas[key].value = theirs[key] ?? '';
        visitType.value = theirs.noteTemplateCode ?? '';
        showPrompts();
        version = theirs.version;
        conflict = false;
        savedRevision = ++revision;
        clearProblems();
        setStatus('Saved');
        (lastArea ?? areas.subjective).focus();
      });
      const withType = Boolean(theirs.noteTemplateCode || visitType.value);
      compared.replaceChildren(el('dl', { className: 'sc-versions' },
        versionOf('Theirs (saved)', draftText(theirs, withType)), versionOf('Mine (not saved)', draftText(written(), withType))),
      actions(keepMine, keepTheirs));
      compare.parentElement.hidden = true;
      keepMine.focus();
    });
    showNotice(el('div', { className: 'sc-conflict' }, notice('Not saved.', 'This draft changed while the editor was open.', 'warning'),
      actions(compare), compared), 'warning');
  }

  // A version of the draft as the conflict shows it: the visit type (`withType`: either version has one), then each
  // section under its name, or "Left empty", as the review tags a field with nothing in it.
  function draftText(shown, withType) {
    const typeName = (code) => (code ? draft.visitTypes.find((type) => type.code === code)?.title ?? code : 'No visit type');
    const part = (name, text) => el('div', {}, el('p', {}, el('strong', { textContent: name })), el('p', { className: 'sc-note__text', textContent: text }));
    const parts = withType ? [part('Visit type', typeName(shown.noteTemplateCode))] : [];
    for (const [name, key] of SECTIONS) {
      parts.push(shown[key] ? part(name, shown[key]) : el('p', {}, el('strong', { textContent: name }), ' ', tag('Left empty')));
    }
    return el('div', { className: 'sc-stack' }, ...parts);
  }

  const changed = () => {
    revision++;
    setStatus('Unsaved changes');
    // An answer about dictating, or the one the editor opened with, goes once the person edits.
    dictated?.clear();
    answered();
    schedule();
  };
  for (const area of Object.values(areas)) {
    area.addEventListener('input', changed);
    area.addEventListener('focus', () => { lastArea = area; });
  }
  visitType.addEventListener('change', () => {
    showPrompts();
    changed();
  });

  const buttons = (disabled) => {
    for (const each of [saveButton, signButton, discardButton]) each.disabled = disabled || dictating;
  };
  // While a dictation is recorded and sent (from Dictate until it is staged or discarded) the draft can't change: the
  // dictation is staged at the version it started with, which a save would move on.
  function setReadOnly(value) {
    dictating = value;
    for (const area of Object.values(areas)) area.readOnly = value;
    visitType.disabled = value;
    buttons(reviewing);
  }
  // "Save draft", and Ctrl+S or Cmd+S as on the web: what was typed since the last save, now.
  const saveNow = async () => {
    if (reviewing) return;
    dictated?.clear();
    answered();
    reviewing = true;
    buttons(true);
    try {
      await save(false);
    } finally {
      reviewing = false;
      buttons(false);
      schedule();
    }
  };
  saveButton.addEventListener('click', saveNow);
  form.addEventListener('keydown', (event) => {
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 's') {
      event.preventDefault();
      void saveNow();
    }
  });
  // "Sign note…": saved, then checked for signing; with nothing in the way, the sign screen, at the saved version.
  signButton.addEventListener('click', async () => {
    if (reviewing) return;
    dictated?.clear();
    answered();
    const fresh = nav.ticket();
    reviewing = true;
    // What this save says is the answer to "Sign note…": it takes the focus, or puts the cursor in the first section
    // to fix.
    answering = true;
    buttons(true);
    try {
      const saved = await save(true);
      // Only from the editor still shown and not being left: an answer after Back opens nothing.
      if (closed || !form.isConnected || !fresh()) return;
      if (saved && saved.problems.length === 0 && revision === savedRevision) {
        openSign();
        return;
      }
      const fix = firstInvalid();
      if (fix) fix.focus();
      else focusAnswer(errors);
    } finally {
      answering = false;
      reviewing = false;
      buttons(false);
      schedule();
    }
  });
  discardButton.addEventListener('click', () => {
    // What was typed is saved first (the guard), so the discard screen shows the draft as it is.
    openDiscard();
  });

  // Leaving (Back, "Sign note…", "Discard draft…", or the chart's own ways out): what is typed is saved first, at the
  // acknowledged version. If it can't be (the server out of reach, a refusal, a conflict), the editor says why and
  // offers the choice: Stay, with the text, or Leave without saving, when what was typed since the last save goes. It
  // never keeps anyone for good; sign-out and the lock don't ask it at all.
  let choosing = null;
  nav.guard = () => {
    choosing ??= (async () => {
      clearTimeout(timer);
      if (revision === savedRevision && !pending) return true;
      // A save that takes more than a few seconds doesn't hold the person: the choice is offered while it goes on, and
      // a save that lands meanwhile lets them go as they asked.
      const saving = (async () => {
        if (pending) await pending;
        if (revision !== savedRevision && !conflict) await save(false);
        return revision === savedRevision;
      })();
      const slow = new Promise((resolve) => { setTimeout(() => resolve('slow'), 3000); });
      const first = await Promise.race([saving, slow]);
      if (first === true || closed) return true;
      return chooseToLeave(first === 'slow' ? saving : null);
    })().finally(() => { choosing = null; });
    return choosing;
  };

  // "Stay" or "Leave without saving", in the editor, by keyboard as by mouse: the focus on Stay, the safe choice, and
  // Escape meaning Stay, as a dialog's. The notice is an alert dialog named by its words, so moving the focus to Stay
  // inside it says them once. `saving`: a save still on its way, which, landing, lets the person go; failing, leaves
  // the choice with its words.
  let choices = 0;
  function chooseToLeave(saving) {
    return new Promise((resolve) => {
      const id = `note-leave-${draft.id}-${++choices}`;
      const state = el('span', { className: 'sc-notice__state', id: `${id}-state` });
      const sentence = el('span', { id: `${id}-words` });
      const say = (still) => {
        state.textContent = still ? 'Still saving.' : 'Not saved.';
        sentence.textContent = still ? ' Stay until the draft is saved, or leave without saving.' : ' Stay to keep your changes, or leave without saving.';
      };
      say(Boolean(saving));
      let over = false;
      const done = (value) => {
        if (over) return;
        over = true;
        gone.disconnect();
        form.removeEventListener('keydown', escape, true);
        choice.remove();
        resolve(value);
      };
      const stayHere = () => {
        done(false);
        // Back in the section the person was in, as after a conflict's choice.
        (lastArea ?? areas.subjective).focus();
      };
      const stay = button('Stay', stayHere, 'sc-btn sc-btn--primary');
      const leave = button('Leave without saving', () => {
        abandoned = true;
        clearTimeout(timer);
        sayUnsaved(false);
        done(true);
      }, 'sc-btn sc-btn--danger');
      const choice = el('div', { className: 'sc-notice sc-notice--warning' }, el('p', {}, state, sentence), actions(stay, leave));
      choice.setAttribute('role', 'alertdialog');
      choice.setAttribute('aria-labelledby', state.id);
      choice.setAttribute('aria-describedby', sentence.id);
      // Escape, anywhere in the editor while the choice is open, is Stay.
      function escape(event) {
        if (event.key !== 'Escape') return;
        event.preventDefault();
        event.stopPropagation();
        stayHere();
      }
      form.addEventListener('keydown', escape, true);
      // The editor closed meanwhile (a sign-out): nothing more to choose, and nothing to open.
      const gone = new MutationObserver(() => { if (!form.isConnected) done(false); });
      gone.observe(document.body, { childList: true, subtree: true });
      void saving?.then((landed) => {
        if (landed) done(true);
        else if (!over) say(false);
      });
      top.prepend(choice);
      stay.focus();
    });
  }

  // Closed from outside the notes screens (another chart opened, the chart or the view left): what is typed is saved
  // then, once, unless it is a sign-out, when it goes, as the offline draft box's does. Either way no autosave fires
  // after: it would be for an editor no longer there. Under the lock the editor stays, as it is, and saves nothing
  // until it opens.
  const watch = new MutationObserver(() => {
    if (form.isConnected) return;
    watch.disconnect();
    closed = true;
    clearTimeout(retryTimer);
    clearTimeout(timer);
    // Gone from the window, by whatever way (left, signed, discarded, another chart, signed out): nothing of it is
    // unsaved any more, whatever its last save does.
    sayUnsaved(false);
    if (signingOut || abandoned) return;
    const last = (async () => {
      if (pending) await pending;
      if (revision !== savedRevision && !conflict) await send(false);
    })();
    flushing.set(draft.id, last);
    void last.finally(() => {
      if (flushing.get(draft.id) === last) flushing.delete(draft.id);
    });
  });
  // Watched once it is on the page (the navigator draws a screen before it shows it).
  let frames = 0;
  const start = () => {
    if (form.isConnected) watch.observe(document.body, { childList: true, subtree: true });
    else if (++frames < 600) requestAnimationFrame(start);
  };
  requestAnimationFrame(start);
  return form;
}

// "Add vital signs to Objective…": the latest day's vital signs, fetched only when asked, shown as text, and added to
// the end of Objective only by "Add to Objective", which then saves as typing does.
function vitalsHelper(nav, draft, objective) {
  const ask_ = el('button', { type: 'button', className: 'sc-btn', textContent: 'Add vital signs to Objective…' });
  // The day's notice, when it isn't today's or there is nothing: "Not today. Taken Nov 10, 2026."
  const day = el('div', { hidden: true });
  const text = el('p', { className: 'sc-note__text' });
  const add = el('button', { type: 'button', className: 'sc-btn', textContent: 'Add to Objective' });
  const titleId = `note-vitals-title-${draft.id}`;
  const offer = el('section', { className: 'sc-panel', hidden: true },
    el('h3', { className: 'sc-panel__title', id: titleId, textContent: 'Vital signs to add to Objective' }), day, text, el('div', { className: 'sc-actions' }, add));
  offer.setAttribute('aria-labelledby', titleId);
  const status = asLive(el('p', { className: 'sc-status' }), 'info');
  status.setAttribute('aria-live', 'polite');
  ask_.addEventListener('click', async () => {
    setText(status, 'Loading vital signs…');
    ask_.disabled = true;
    try {
      const answer = await ask('notes_vitals', { patient: nav.patient.id, draftId: draft.id });
      if (answer.failed) {
        setText(status, answer.failed.kind === 'stopped' ? '' : 'Vital signs not loaded. Try again.');
        return;
      }
      const result = answer.value;
      text.textContent = result.text || '';
      add.hidden = !result.text;
      const shownDay = !result.text ? notice('No vital signs to add.', '', 'warning')
        : result.today ? null : notice('Not today.', `Taken ${result.day}.`, 'warning');
      day.replaceChildren(...(shownDay ? [shownDay] : []));
      day.hidden = !shownDay;
      offer.hidden = false;
      setText(status, '');
      (result.text ? add : ask_).focus();
    } finally {
      ask_.disabled = false;
    }
  });
  add.addEventListener('click', () => {
    objective.value = objective.value === '' ? text.textContent : `${objective.value}\n\n${text.textContent}`;
    objective.dispatchEvent(new Event('input'));
    offer.hidden = true;
    objective.focus();
    objective.setSelectionRange(objective.value.length, objective.value.length);
    setText(status, 'Vital signs added to Objective.');
  });
  return [el('div', { className: 'sc-actions' }, ask_), offer, status];
}

// "Dictate into this draft", offered only when dictation can be taken (the editor's answer says so, as the Dictate page
// decides it): what is typed saved first; then the dictation started on the server (notes_dictate_start), so that a
// refusal costs nothing; only then the microphone, in the web view's own recording format (never a fixed one: the server
// normalizes it), up to the dictation's time, holding the lock off while it lasts, as the offline recorder does; then
// the recording sent, stopped and staged (notes_dictate_send), and the review opens. Given up before it is sent (the
// editor left, the lock, an empty recording, no microphone), the recording goes, unsent, and its review is discarded.
// The words are the guide's (docs/brand: Dictation) and the web's Dictate page's: "Stop" while recording, the status line
// "Recording. Speak your note, then select Stop.", and a minute, 30 and 10 seconds before the limit, what is left. An
// answer to the control (a refusal, nothing recorded) takes the focus and goes once the person next uses the control or
// edits (`clear`). Returns { element, clear }.
const DICTATION_SECONDS = 180;

function dictation(nav, draft, { saveFirst, closedNow, openReview, setReadOnly, notStarted = null }) {
  const status = el('p', { className: 'sc-status' });
  status.setAttribute('role', 'status');
  status.setAttribute('aria-live', 'polite');
  const place = el('div');
  // A start just refused (notStarted, editorScreen): the answer to "Dictate into this draft", focused as the editor is
  // drawn again (notes.js), until the person next uses the control, edits or saves.
  const refusal = () => asAnswer(notice('Dictation not started.', notStartedWords(notStarted), 'warning'));
  if (!draft.canDictate) {
    // With no dictation to take, the standing line, or in its place the answer that just said so, until it is cleared.
    const standing = () => notice('Dictation unavailable.', '', 'warning');
    place.replaceChildren(notStarted != null ? refusal() : standing());
    return { element: place, clear: () => { if (place.querySelector('[data-focus]')) place.replaceChildren(standing()); } };
  }
  const clear = () => place.replaceChildren();
  if (notStarted != null) place.replaceChildren(refusal());
  // An answer to the control, in its place, with the focus.
  const answer = (shown) => {
    place.replaceChildren(asAnswer(shown) ?? '');
    focusAnswer(place);
  };
  const control = el('button', { type: 'button', className: 'sc-btn', textContent: 'Dictate into this draft' });
  let recorder = null;
  let cancelled = false;
  const reset = () => {
    control.textContent = 'Dictate into this draft';
    control.disabled = false;
    setReadOnly(false);
  };
  const ids = () => ({ patient: nav.patient.id, draftId: draft.id });

  control.addEventListener('click', async () => {
    if (recorder?.state === 'recording') {
      recorder.stop();
      return;
    }
    control.disabled = true;
    clear();
    setText(status, '');
    const version = await saveFirst();
    if (version == null) {
      control.disabled = false;
      answer(notice("Can't dictate yet.", 'Save the draft first.', 'danger'));
      return;
    }
    // From here until the dictation is staged or given up, the draft can't change (setReadOnly).
    setReadOnly(true);
    const fresh = nav.ticket();
    setText(status, 'Starting the dictation…');
    const begun = await ask('notes_dictate_start', { ...ids(), version });
    if (!fresh() || !control.isConnected) {
      // Left while it was starting: its review discarded, so the draft isn't left with a dictation nobody is recording.
      if (begun.value) void ask('notes_discard_review', { ...ids(), reviewId: begun.value.reviewId });
      return;
    }
    setText(status, '');
    if (!begun.value) {
      reset();
      // Not confirmed (a 5xx: "Dictation isn't available right now."): it may have started. The draft drawn again says
      // whether a dictation waits on it, and editorScreen answers from that.
      if (begun.failed.kind === 'unknown') return nav.redraw({ dictationStart: begun.failed.words ?? '' });
      if (begun.failed.kind === 'stopped') return afterUnlock(nav, () => nav.redraw({}), () => !control.isConnected);
      answer(failureNotice(begun.failed, 'Dictation not started.'));
      return;
    }
    const started = begun.value;
    const seconds = Math.min(DICTATION_SECONDS, started.maxSeconds ?? DICTATION_SECONDS);
    // Given up before anything was sent: the review discarded, so the draft can be dictated into again.
    const giveUp = () => { void ask('notes_discard_review', { ...ids(), reviewId: started.reviewId }); };
    cancelled = false;
    let stream = null;
    let lockWatch = null;
    let timer = null;
    // What the status line says as the limit nears (the web's words).
    let nearing = [];
    // The microphone released, and the lock no longer held off, on every way this ends.
    const release = () => {
      clearTimeout(timer);
      nearing.forEach(clearTimeout);
      status.dataset.state = 'idle';
      clearInterval(lockWatch);
      stream?.getTracks().forEach((track) => track.stop());
      stream = null;
      holdLock(false);
    };
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio: true });
      const parts = [];
      const made = new MediaRecorder(stream);
      recorder = made;
      made.addEventListener('dataavailable', ({ data }) => {
        if (data.size) parts.push(data);
      });
      made.addEventListener('stop', async () => {
        release();
        const type = parts[0]?.type || made.mimeType;
        recorder = null;
        if (cancelled || closedNow() || !control.isConnected) {
          giveUp();
          if (control.isConnected) reset();
          return;
        }
        control.disabled = true;
        control.textContent = 'Dictate into this draft';
        const audio = new Blob(parts, { type });
        if (audio.size === 0) {
          giveUp();
          reset();
          setText(status, '');
          answer(notice('Nothing recorded.', 'Check the microphone, then dictate again.', 'danger'));
          return;
        }
        setText(status, 'Sending the dictation…');
        const sending = nav.ticket();
        const bytes = Array.from(new Uint8Array(await audio.arrayBuffer()));
        const done = await ask('notes_dictate_send', { ...ids(), reviewId: started.reviewId, version, sessionId: started.sessionId,
          maxChunkBytes: started.maxChunkBytes, mediaType: type, audio: bytes });
        // Only for the editor still shown and not being left: an answer after Back, or for another draft, does nothing.
        if (!sending() || !control.isConnected) return;
        setText(status, '');
        reset();
        if (done.value) return openReview(done.value.reviewId);
        // Not confirmed, or stopped part way: the draft drawn again says where it got to ("Dictation not reviewed").
        if (done.failed.kind === 'unknown' || done.failed.kind === 'problem') return nav.redraw({ warning: failureNotice(done.failed, 'Dictation not sent.') });
        // Locked, or the sign-in over, while it was on its way: it may have been staged. The editor read again once the
        // lock opens, so a dictation waiting on the draft offers "Resume dictation review".
        if (done.failed.kind === 'stopped') return afterUnlock(nav, () => nav.redraw({}), () => !control.isConnected);
        answer(failureNotice(done.failed, 'Dictation not sent.'));
      });
      // The editor closed while recording: the recording goes, unsent.
      const watch = new MutationObserver(() => {
        if (control.isConnected) return;
        watch.disconnect();
        cancelled = true;
        if (recorder?.state === 'recording') recorder.stop();
      });
      watch.observe(document.body, { childList: true, subtree: true });
      made.start();
      holdLock(true);
      timer = setTimeout(() => {
        if (recorder?.state === 'recording') recorder.stop();
      }, seconds * 1000);
      // The lock taken while recording (by hand, or the sign-in ending): the recording stops there and goes, unsent.
      lockWatch = setInterval(() => {
        if (!locked || recorder?.state !== 'recording') return;
        cancelled = true;
        recorder.stop();
        // Nobody acted on the control: the lock did. Said as it happens, never focused.
        setText(status, '');
        place.replaceChildren(asLive(notice('Recording discarded.', 'The window locked.', 'warning'), 'warning'));
      }, 250);
      control.textContent = 'Stop';
      control.disabled = false;
      // The control was disabled while the dictation started, which dropped the focus: it is back on Stop.
      if (!document.activeElement || document.activeElement === document.body) control.focus();
      setText(status, 'Recording. Speak your note, then select Stop.');
      // The danger dot beside the status line while recording (docs/brand: Dictation), as on the web's Dictate page.
      status.dataset.state = 'recording';
      const limit = Math.max(1, Math.round(seconds / 60));
      nearing = [[60, `Dictation stops in a minute, at its ${limit}-minute limit.`],
        [30, '30 seconds of dictation left. Stop soon, then dictate the rest separately.'],
        [10, '10 seconds of dictation left. Stop soon, then dictate the rest separately.']]
        .filter(([left]) => seconds > left)
        .map(([left, words]) => setTimeout(() => { if (recorder?.state === 'recording') setText(status, words); }, (seconds - left) * 1000));
    } catch {
      release();
      recorder = null;
      giveUp();
      reset();
      setText(status, '');
      answer(notice('Dictation not started.', 'Check the microphone permission.', 'danger'));
    }
  });
  // Listening to a visit stays in the web app, at the clinic (its consent and who each voice is): said in words here.
  const listening = el('p', { className: 'sc-field__hint', textContent: 'To listen to the visit, use the web app at the clinic.' });
  return { element: el('div', { className: 'sc-stack' }, actions(control), status, listening, place), clear };
}

// `then()` once the window is unlocked, unless `gone()` says the editor has closed meanwhile.
function afterUnlock(nav, then, gone = () => false) {
  const check = () => {
    if (gone() || !nav.isOpen()) return;
    if (locked) setTimeout(check, 750);
    else void then();
  };
  setTimeout(check, 750);
}
