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
// what was sent. Imports only what is after it in main.js's list.

import { ask, announced, failureNotice, link } from '../admin/common.js';
import { el, notice } from '../dom.js';
import { holdLock } from '../charts/recording.js';
import { signingOut } from '../patients/parts.js';
import { expandTyped } from '../quick-text.js';
import { locked } from '../state.js';

// The last save of each draft from an editor that closed, while it is on its way: opening the draft again waits for it.
const flushing = new Map();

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
    const heading = el('h2', { tabIndex: -1 }, 'Clinical note ', el('span', { className: 'sc-tag sc-tag--warning', textContent: 'Draft · unsigned' }));
    holder.append(nav.backLink('Back to notes'), heading);
    if (extra.warning) holder.append(extra.warning);
    if (answer.failed) {
      // Asked under the lock: drawn again once it opens.
      if (answer.failed.kind === 'stopped') afterUnlock(nav, () => nav.redraw({}));
      const shown = failureNotice(answer.failed, 'Not shown.', () => nav.redraw());
      if (shown) holder.append(shown);
      return;
    }
    const draft = answer.value;
    nav.zone = draft.clinicTimeZone;
    // With the clinic's server out of reach, the draft as last saved, and no editor: nothing could be saved.
    if (!draft.canWrite) {
      holder.append(notice('Read-only.', 'Saving needs the clinic\'s server.', 'warning'), sectionsOf(draft.saved));
      return;
    }
    // A dictation waiting on the draft: its review, from here.
    if (draft.dictationWaiting) {
      holder.append(el('p', { className: 'sc-notice sc-notice--warning' }, el('span', { className: 'sc-notice__state', textContent: 'Dictation not reviewed.' }), ' ',
        ...(draft.activeReviewId ? [link('Resume dictation review', () => openReview(draft.activeReviewId))] : [])));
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
    holder.append(editorForm(nav, draft, { openSign, openDiscard, openReview, sectionsOf }));
  };
}

function editorForm(nav, draft, { openSign, openDiscard, openReview, sectionsOf }) {
  const form = el('form', { className: 'sc-form sc-form--wide sc-editor', noValidate: true });
  // What is said above the sections: the way-out choice, then the save's notices (each in its own box, in its own tone),
  // then Dictate, spaced as a stack.
  const top = el('div', { className: 'sc-stack' });
  const errors = el('div', { hidden: true, tabIndex: -1 });
  errors.setAttribute('role', 'alert');
  top.append(errors);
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
  for (const [title, key, rows] of SECTIONS) {
    const id = `note-${key}-${draft.id}`;
    const definition = el('p', { className: 'sc-field__hint', id: `${id}-definition`, textContent: draft.definitions[title] ?? '' });
    const prompt = el('p', { className: 'sc-field__hint', id: `${id}-prompt`, hidden: true });
    const area = el('textarea', { className: 'sc-field__input', id, name: key, rows, value: draft[key] });
    area.setAttribute('aria-describedby', `${definition.id} ${prompt.id}`);
    area.addEventListener('input', expandTyped);
    areas[key] = area;
    prompts[key] = prompt;
    const field = el('div', { className: 'sc-field sc-field--wide' }, el('label', { className: 'sc-field__label', htmlFor: id, textContent: title }), definition, prompt, area);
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
  if (!draft.dictationWaiting) top.append(dictation(nav, draft, { saveFirst: async () => {
    if (pending) await pending;
    if (revision !== savedRevision) await save(false);
    return revision === savedRevision ? version : null;
  }, closedNow: () => closed, openReview, setReadOnly }));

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
  const setStatus = (text) => { status.textContent = text; };
  const showErrors = (messages) => {
    errors.replaceChildren(...(messages.length ? [el('div', { className: 'sc-notice sc-notice--danger' }, ...messages.map((message) => el('p', { textContent: message })))] : []));
    errors.hidden = messages.length === 0;
  };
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
        showErrors(done.value.problems);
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
        showErrors(Object.values(failed.fields ?? {}).flat().length ? Object.values(failed.fields).flat() : [failed.words]);
      } else if (failed.kind === 'unknown') {
        showErrors(['The clinic\'s server didn\'t confirm this save. Checking whether it was saved…']);
        await resync(sent, sentRevision);
      } else {
        const shown = failureNotice(failed, 'Not saved.');
        errors.replaceChildren(...(shown ? [shown] : []));
        errors.hidden = !shown;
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
      else showErrors(['The clinic\'s server didn\'t confirm this save. Your text is still here. Select Save draft to try again.']);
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
    showErrors([]);
    setStatus(revision === savedRevision ? 'Saved' : 'Unsaved changes');
    schedule();
  }

  // Saved elsewhere since this editor opened it: the text typed here stays, and nothing is saved over the other until the
  // clinician chooses. "Show the saved draft" shows it beside, read-only, and adopts nothing; then "Keep mine" saves
  // what is here at the version just shown, and "Keep the saved one" puts the saved draft in the editor, dropping what
  // was typed here.
  function showConflict() {
    const saved = el('div');
    const show = el('button', { type: 'button', className: 'sc-btn', textContent: 'Show the saved draft' });
    show.addEventListener('click', async () => {
      show.disabled = true;
      const fresh = await ask('notes_editor', { patient: nav.patient.id, draftId: draft.id });
      show.disabled = false;
      if (closed) return;
      if (!fresh.value) {
        saved.replaceChildren(failureNotice(fresh.failed, 'Not shown.') ?? '');
        return;
      }
      const theirs = fresh.value;
      const mine = el('button', { type: 'button', className: 'sc-btn sc-btn--primary', textContent: 'Keep mine' });
      const keepSaved = el('button', { type: 'button', className: 'sc-btn', textContent: 'Keep the saved one' });
      mine.addEventListener('click', async () => {
        version = theirs.version;
        conflict = false;
        revision++;
        // The buttons go with the notice: the focus goes back to the section the person was in.
        (lastArea ?? areas.subjective).focus();
        showErrors([]);
        await save(false);
      });
      keepSaved.addEventListener('click', () => {
        for (const [, key] of SECTIONS) areas[key].value = theirs[key] ?? '';
        visitType.value = theirs.noteTemplateCode ?? '';
        showPrompts();
        version = theirs.version;
        conflict = false;
        savedRevision = ++revision;
        showErrors([]);
        setStatus('Saved');
        (lastArea ?? areas.subjective).focus();
      });
      saved.replaceChildren(el('details', { open: true }, el('summary', { textContent: 'The saved draft' }), sectionsOf(theirs.saved)),
        el('p', { textContent: 'Keep mine saves the text in the editor over the saved draft. Keep the saved one puts the saved draft in the editor, and what you typed goes.' }),
        el('div', { className: 'sc-actions' }, mine, keepSaved));
      show.hidden = true;
      mine.focus();
    });
    errors.replaceChildren(el('div', { className: 'sc-notice sc-notice--danger' }, el('p', {}, el('span', { className: 'sc-notice__state', textContent: 'Not saved.' }),
      ' This draft was saved elsewhere since you opened it. Your text is still here. Show the saved draft to compare, then keep one.'),
    el('div', { className: 'sc-actions' }, show), saved));
    errors.hidden = false;
  }

  const changed = () => {
    revision++;
    setStatus('Unsaved changes');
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
    const fresh = nav.ticket();
    reviewing = true;
    buttons(true);
    try {
      const saved = await save(true);
      // Only from the editor still shown and not being left: an answer after Back opens nothing.
      if (closed || !form.isConnected || !fresh()) return;
      if (saved && saved.problems.length === 0 && revision === savedRevision) {
        openSign();
        return;
      }
      if (!errors.hidden) errors.focus();
    } finally {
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

  // "Stay" or "Leave without saving", in the editor, by keyboard as by mouse. `saving`: a save still on its way, which,
  // landing, lets the person go; failing, leaves the choice with its words.
  function chooseToLeave(saving) {
    return new Promise((resolve) => {
      const stay = el('button', { type: 'button', className: 'sc-btn sc-btn--primary', textContent: 'Stay' });
      const leave = el('button', { type: 'button', className: 'sc-btn sc-btn--danger', textContent: 'Leave without saving' });
      const words = el('p', {}, el('span', { className: 'sc-notice__state', textContent: saving ? 'Still saving.' : 'Not saved.' }),
        saving ? ' The clinic\'s server hasn\'t answered yet. Stay to keep your text here, or leave without saving it: what you typed since the last save may be lost.'
          : ' What you typed since the last save isn\'t on the clinic\'s server. Stay to keep it here, or leave without saving it: it will be lost.');
      const choice = el('div', { className: 'sc-notice sc-notice--warning', tabIndex: -1 }, words, el('div', { className: 'sc-actions' }, stay, leave));
      choice.setAttribute('role', 'alert');
      let over = false;
      const done = (value) => {
        if (over) return;
        over = true;
        gone.disconnect();
        choice.remove();
        resolve(value);
      };
      // The editor closed meanwhile (a sign-out): nothing more to choose, and nothing to open.
      const gone = new MutationObserver(() => { if (!form.isConnected) done(false); });
      gone.observe(document.body, { childList: true, subtree: true });
      void saving?.then((landed) => {
        if (landed) done(true);
        else if (!over) {
          words.replaceChildren(el('span', { className: 'sc-notice__state', textContent: 'Not saved.' }),
            ' What you typed since the last save isn\'t on the clinic\'s server. Stay to keep it here, or leave without saving it: it will be lost.');
        }
      });
      stay.addEventListener('click', () => {
        done(false);
        // Back in the section the person was in, as after a conflict's choice.
        (lastArea ?? areas.subjective).focus();
      });
      leave.addEventListener('click', () => {
        abandoned = true;
        clearTimeout(timer);
        done(true);
      });
      top.prepend(choice);
      choice.focus();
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
  const day = el('p', { className: 'sc-notice sc-notice--warning', hidden: true });
  const text = el('p', { className: 'sc-note__text' });
  const add = el('button', { type: 'button', className: 'sc-btn', textContent: 'Add to Objective' });
  const titleId = `note-vitals-title-${draft.id}`;
  const offer = el('section', { className: 'sc-panel', hidden: true },
    el('h3', { className: 'sc-panel__title', id: titleId, textContent: 'Vital signs to add to Objective' }), day, text, el('div', { className: 'sc-actions' }, add));
  offer.setAttribute('aria-labelledby', titleId);
  const status = announced(el('p', { className: 'sc-status' }), 'info');
  status.setAttribute('aria-live', 'polite');
  ask_.addEventListener('click', async () => {
    status.textContent = 'Loading vital signs…';
    ask_.disabled = true;
    try {
      const answer = await ask('notes_vitals', { patient: nav.patient.id, draftId: draft.id });
      if (answer.failed) {
        status.textContent = answer.failed.kind === 'stopped' ? '' : 'The vital signs couldn\'t be loaded. Try again.';
        return;
      }
      const result = answer.value;
      text.textContent = result.text || '';
      add.hidden = !result.text;
      day.textContent = !result.text ? 'No vital signs to add.' : result.today ? '' : `Not today. These were taken on ${result.day}.`;
      day.hidden = day.textContent === '';
      offer.hidden = false;
      status.textContent = '';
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
    status.textContent = 'Vital signs added to Objective.';
  });
  return [el('div', { className: 'sc-actions' }, ask_), offer, status];
}

// "Dictate into this draft", offered only when dictation can be taken (the editor's answer says so, as the Dictate page
// decides it): what is typed saved first; then the dictation started on the server (notes_dictate_start), so that a
// refusal costs nothing; only then the microphone, in the web view's own recording format (never a fixed one: the server
// normalizes it), up to the dictation's time, holding the lock off while it lasts, as the offline recorder does; then
// the recording sent, stopped and staged (notes_dictate_send), and the review opens. Given up before it is sent (the
// editor left, the lock, an empty recording, no microphone), the recording goes, unsent, and its review is discarded.
const DICTATION_SECONDS = 180;

function dictation(nav, draft, { saveFirst, closedNow, openReview, setReadOnly }) {
  const status = el('p', { className: 'sc-status' });
  status.setAttribute('role', 'status');
  status.setAttribute('aria-live', 'polite');
  const place = el('div');
  if (!draft.canDictate) {
    return el('div', {}, notice('Dictation unavailable.', '', 'warning'), place);
  }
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
    place.replaceChildren();
    status.textContent = '';
    const version = await saveFirst();
    if (version == null) {
      control.disabled = false;
      place.replaceChildren(announced(notice('Not dictated.', 'Save the draft first.', 'danger'), 'danger'));
      return;
    }
    // From here until the dictation is staged or given up, the draft can't change (setReadOnly).
    setReadOnly(true);
    const fresh = nav.ticket();
    status.textContent = 'Starting the dictation…';
    const begun = await ask('notes_dictate_start', { ...ids(), version });
    if (!fresh() || !control.isConnected) {
      // Left while it was starting: its review discarded, so the draft isn't left with a dictation nobody is recording.
      if (begun.value) void ask('notes_discard_review', { ...ids(), reviewId: begun.value.reviewId });
      return;
    }
    status.textContent = '';
    if (!begun.value) {
      reset();
      // Not confirmed: it may have started. The draft drawn again says whether a dictation waits on it.
      if (begun.failed.kind === 'unknown') return nav.redraw({ warning: announced(notice('Not dictated.', begun.failed.words, 'warning'), 'warning') });
      if (begun.failed.kind === 'stopped') return afterUnlock(nav, () => nav.redraw({}), () => !control.isConnected);
      place.replaceChildren(failureNotice(begun.failed, 'Not dictated.') ?? '');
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
    // The microphone released, and the lock no longer held off, on every way this ends.
    const release = () => {
      clearTimeout(timer);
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
          place.replaceChildren(announced(notice('Not dictated.', 'The recording is empty.', 'danger'), 'danger'));
          return;
        }
        status.textContent = 'Sending the dictation…';
        const sending = nav.ticket();
        const bytes = Array.from(new Uint8Array(await audio.arrayBuffer()));
        const done = await ask('notes_dictate_send', { ...ids(), reviewId: started.reviewId, version, sessionId: started.sessionId,
          maxChunkBytes: started.maxChunkBytes, mediaType: type, audio: bytes });
        // Only for the editor still shown and not being left: an answer after Back, or for another draft, does nothing.
        if (!sending() || !control.isConnected) return;
        status.textContent = '';
        reset();
        if (done.value) return openReview(done.value.reviewId);
        // Not confirmed, or stopped part way: the draft drawn again says where it got to ("Dictation not reviewed").
        if (done.failed.kind === 'unknown' || done.failed.kind === 'problem') return nav.redraw({ warning: failureNotice(done.failed, 'Not dictated.') });
        // Locked, or the sign-in over, while it was on its way: it may have been staged. The editor read again once the
        // lock opens, so a dictation waiting on the draft offers "Resume dictation review".
        if (done.failed.kind === 'stopped') return afterUnlock(nav, () => nav.redraw({}), () => !control.isConnected);
        place.replaceChildren(failureNotice(done.failed, 'Not dictated.') ?? '');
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
        place.replaceChildren(announced(notice('Not dictated.', 'The window locked, so the recording was discarded.', 'warning'), 'warning'));
      }, 250);
      control.textContent = 'Stop and send';
      control.disabled = false;
      status.textContent = `Dictating. Stops at ${seconds % 60 === 0 ? `${seconds / 60} ${seconds === 60 ? 'minute' : 'minutes'}` : `${seconds} seconds`}.`;
    } catch {
      release();
      recorder = null;
      giveUp();
      reset();
      status.textContent = 'Microphone unavailable. Check the microphone permission.';
    }
  });
  // Listening to a visit stays in the web app, at the clinic (its consent and who each voice is): said in words here.
  const listening = el('p', { className: 'sc-field__hint', textContent: 'To listen to the visit, use the web app at the clinic.' });
  return el('div', { className: 'sc-stack' }, el('div', { className: 'sc-actions' }, control), status, listening, place);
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
