// The patient's notes, opened from the chart in the Patients view ("Notes", in the Clinical notes panel): the
// clinician's drafts and the signed notes, as the web chart lists them; a signed note with its addenda and visit
// summaries, as its page shows it (View); and a draft as the server has it, to sign (Confirm signature) or discard
// (Discard draft). The forms that change a signed note are in forms.js. Every screen asks the Rust side (notes.rs),
// which asks the server each time: nothing of a note is kept on this computer, so with no server a screen says it needs
// one. The words are the web pages'.
//
// A note is typed in the editor (editor.js), online, as on the web's Edit page; the offline draft box in Offline charts
// is another thing, and a draft it last saved opens in the editor with its text in Subjective, as on the web.
//
// The screens are drawn one at a time in the chart action's place (patients/actions.js), each with a way back to the
// one it was opened from: the list back to the chart, a note or the editor back to the list, a form back to its note, the
// sign screen back to the editor.
// Imports only what is after it in main.js's list.

import { ask } from '../admin/common.js';
import { registerChartAction } from '../patients/actions.js';
import { locked } from '../state.js';
import { call } from '../tauri.js';
import { clinicTime } from '../time.js';
import {
  actions, answerNotice, asAnswer, backLink, busy, button, el, failureNotice, focusAnswer, link, loading, muted, notice, pageHead, tag,
  title,
} from '../dom.js';
import { editorScreen } from './editor.js';
import { addendumForm, sensitivityForm, summaryForm, withdrawForm } from './forms.js';
import { reviewScreen } from './review.js';

// Opened with `{ note }` (openChartAction('notes', { note }), as the inbox opens a signed note), that note's screen at
// once, its way back the Notes list as usual; otherwise the list.
registerChartAction({
  id: 'notes', label: 'Notes', panel: 'notes',
  open: (patient, screen, params) => (params?.note
    ? navigator(patient, screen).fromList(noteScreen(params.note), {}, listScreen())
    : navigator(patient, screen).open(listScreen())),
});

// The way between the notes screens, inside the chart action's place. Each screen is a function that draws into an
// element it is given, with this navigator, asking the server first; the place shows "Loading…" meanwhile. Nothing is
// asked or drawn for a screen that has closed: each change of screen is a request of its own (a counter), and only the
// latest, while the chart action is still the one shown, touches the place, which another screen may have now.
function navigator(patient, screen) {
  const stack = [];
  let requests = 0;
  // Each way between screens counts here as it starts, before the screen shown is asked whether it may be left: an
  // answer to something asked from a screen (its ticket, below) acts only while no way has started since.
  let moves = 0;
  // One way at a time: a second click while one is on its way (a slow save before Back) does nothing.
  let moving = false;
  const nav = {
    patient,
    zone: 'UTC',
    // What the screen shown asks before the person leaves it: the editor saves what is typed first, and when it can't,
    // asks whether to stay or leave without saving (editor.js). Each screen drawn sets its own, or none. Asked too before
    // the chart action itself closes (screen.beforeClose, patients/actions.js): the chart's Back, another view, another
    // chart.
    guard: null,
    isOpen: () => screen.isOpen(),
    // Set once anything was written from these screens (a note signed, an addendum, a sensitivity change, a summary
    // released or withdrawn, a draft started or discarded, or one of them perhaps done): the chart is then asked of the
    // server again whichever way the person goes back to it.
    wrote: false,
    // "Back to chart", from the list: the chart, asked again when something was written.
    backToChart(...pageActions) {
      return pageHead(backLink('Back to chart', () => move(() => screen.close({ refresh: nav.wrote }))), ...pageActions);
    },
    // Taken when a screen asks something: true while it is still the screen shown and no way to another has started
    // since, so a late answer never acts on another screen (or this one, being left).
    ticket() {
      const at = moves;
      const shown = requests;
      return () => screen.isOpen() && at === moves && shown === requests;
    },
    // A screen over the one shown.
    open: (draw) => move(() => {
      stack.push(draw);
      return show(draw);
    }),
    // The screen shown, drawn again (asked of the server again), with `extra` for it: what was just done, or a notice.
    // Left first, as any way out is, so typed text is saved before the editor is drawn again.
    redraw: (extra) => move(() => show(stack.at(-1), extra)),
    // In place of the screen shown, as when a draft just signed becomes its note.
    replace: (draw, extra) => move(() => {
      stack[stack.length - 1] = draw;
      return show(draw, extra);
    }),
    // The list again, with `draw` over it when given: once a draft is signed or discarded, the screens that showed it
    // as a draft are gone from the way back.
    fromList: (draw, extra, list) => move(() => {
      if (list) stack.splice(0, stack.length, list);
      stack.length = 1;
      if (draw) stack.push(draw);
      return show(stack.at(-1), extra);
    }),
    // Back to the screen this one was opened from, drawn again with `extra`; from the first, back to the chart.
    back: (extra) => move(() => {
      stack.pop();
      if (!stack.length) {
        nav.guard = null;
        return screen.close({ refresh: nav.wrote });
      }
      return show(stack.at(-1), extra);
    }),
    // The way back to the screen this one was opened from, in its words.
    backLink(words) {
      return pageHead(backLink(words, () => nav.back()));
    },
  };

  async function move(then) {
    if (!screen.isOpen() || moving) return undefined;
    moving = true;
    try {
      if (!(await leaving())) return undefined;
      if (!screen.isOpen()) return undefined;
    } finally {
      moving = false;
    }
    return then();
  }

  // Whether the screen shown may be left now (its guard), and the guard gone once it may.
  async function leaving() {
    moves++;
    if (nav.guard && !(await nav.guard())) return false;
    nav.guard = null;
    return true;
  }
  screen.beforeClose?.(leaving);

  async function show(draw, extra = {}) {
    if (!screen.isOpen()) return;
    const mine = ++requests;
    nav.guard = null;
    const holder = el('div');
    screen.element.replaceChildren(loading());
    await draw(holder, extra, nav);
    if (!screen.isOpen() || mine !== requests || stack.at(-1) !== draw) return;
    screen.element.replaceChildren(holder);
    // The answer to what was just done ("Addendum signed.", "Not confirmed. …") takes the focus; otherwise the title.
    if (!focusAnswer(holder)) holder.querySelector('h2')?.focus();
  }

  return nav;
}

// A screen asked for while the window was locked (nothing drawn but its heading): drawn again once it opens, if it is
// still the one shown.
function whenUnlocked(nav) {
  const check = () => {
    if (!nav.isOpen()) return;
    if (locked) setTimeout(check, 750);
    else nav.redraw({});
  };
  setTimeout(check, 750);
}

// A screen's title over the chart (h2), its tags on its line.
const heading = (words, ...tags) => title(2, words, ...tags);

// A notice whose last words are a link ("Sensitive items hidden. 2 signed notes are not shown. Show sensitive items").
const withLink = (shown, words, go) => {
  shown.append(' ', link(words, go));
  return shown;
};

// What was just done (the page's "Addendum signed." and the rest), or a warning about it (a change not confirmed): the
// answer to the person's action, which takes the focus when the screen is shown (the navigator's show).
function extraNotices({ done, warning } = {}) {
  return [
    ...(done ? [answerNotice(done, '', 'success')] : []),
    ...(warning ? [asAnswer(warning)] : []),
  ];
}

// A read that didn't happen: its notice, "Try again" asking again.
function unread(holder, failed, nav) {
  if (failed.kind === 'stopped') {
    whenUnlocked(nav);
    return;
  }
  const shown = failureNotice(failed, 'Not shown.', () => nav.redraw());
  if (shown) holder.append(shown);
}

// The chart's notes panel: "Your drafts" and "Signed notes", each signed note by when it was signed on the clinic's
// clock, with its tags, as the web chart lists them ("New note" on the line above the title, as a clinic page's action).
// The list's answer names no author or visit type for a note, and no time for a draft, so none is shown.
export function listScreen({ sensitive = false } = {}) {
  const draw = async (holder, extra, nav) => {
    const answer = await ask('notes_list', { patient: nav.patient.id, sensitive });
    if (answer.failed) {
      holder.append(nav.backToChart(), heading('Clinical notes'), ...extraNotices(extra));
      return unread(holder, answer.failed, nav);
    }
    const list = answer.value;
    nav.zone = list.clinicTimeZone;
    const again = (shown) => nav.replace(listScreen({ sensitive: shown }));
    // Where "New note" answers when it couldn't start a draft: under the title.
    const place = el('div');
    const start = list.onPanel ? button('New note', () => newNote(nav, place, start), 'sc-btn sc-btn--compact') : null;
    holder.append(start ? nav.backToChart(start) : nav.backToChart(), heading('Clinical notes'), ...extraNotices(extra), place);
    // "Sensitive items shown." only while a sensitive note is on the list: once none is (the only one unmarked), there
    // is nothing shown to log, and nothing to hide.
    if (list.sensitiveShown && list.notes.some((note) => note.sensitive)) {
      holder.append(withLink(notice('Sensitive items shown.', 'Your view is logged.', 'info'), 'Hide sensitive items', () => again(false)));
    } else if (list.sensitiveHidden > 0) {
      const n = list.sensitiveHidden;
      holder.append(withLink(notice('Sensitive items hidden.', `${n} signed ${n === 1 ? 'note is' : 'notes are'} not shown.`, 'info'),
        'Show sensitive items', () => again(true)));
    }
    if (!list.onPanel) holder.append(muted('To write a note, add this patient to My patients.'));
    if (list.drafts.length) {
      holder.append(el('section', { className: 'sc-sheet' }, el('h3', { textContent: 'Your drafts' }), el('ul', { className: 'sc-list' },
        ...list.drafts.map((draft) => el('li', {}, link('Open draft', () => nav.open(editor(nav, draft.id))), ' ', tag('Draft · unsigned', 'warning'))))));
    }
    const signed = el('section', { className: 'sc-sheet' }, el('h3', { textContent: 'Signed notes' }));
    if (list.notes.length) {
      signed.append(el('ul', { className: 'sc-list' }, ...list.notes.map((note) => el('li', {},
        link(`Signed note · ${clinicTime(note.signedAt, list.clinicTimeZone)}`, () => nav.open(noteScreen(note.id, { sensitive }))),
        ...(note.sensitive ? [' ', tag('Sensitive', 'warning')] : []),
        ...(note.summaryReleased ? [' ', tag('Summary released')] : [])))));
    } else {
      signed.append(muted(list.sensitiveHidden > 0 ? 'No other signed notes.' : 'No signed notes.'));
    }
    holder.append(signed);
  };
  return draw;
}

// "New note": a draft of the clinician's own, on the server, opened in the editor (editor.js).
async function newNote(nav, place, control) {
  control.disabled = true;
  try {
    const started = await ask('notes_start', { patient: nav.patient.id });
    if (started.value || started.failed.kind === 'unknown') nav.wrote = true;
    if (started.value) return nav.open(editor(nav, started.value.id));
    // Not confirmed: it may have been started. The list, asked again, shows whether it was, before anything else is sent.
    if (started.failed.kind === 'unknown') return nav.redraw({ warning: failureNotice(started.failed, 'Not started.') });
    place.replaceChildren(asAnswer(failureNotice(started.failed, 'Not started.')) ?? '');
    focusAnswer(place);
  } finally {
    control.disabled = false;
  }
}

// The editor for a draft, its "Sign note…" and "Discard draft…" opening the draft's sign screen over it.
const editor = (nav, draftId) => editorScreen(nav, draftId, {
  openSign: () => nav.open(draftScreen(draftId)),
  openDiscard: () => nav.open(discardScreen(draftId)),
  openReview: (reviewId) => nav.open(reviewScreen(nav, draftId, reviewId, { sectionsOf })),
  sectionsOf,
});

// A signed note, read-only, with its addenda and its visit summaries (the View page).
export function noteScreen(noteId, { sensitive = false } = {}) {
  const draw = async (holder, extra, nav) => {
    const answer = await ask('notes_note', { patient: nav.patient.id, noteId, sensitive: sensitive || Boolean(extra.showSensitive) });
    holder.append(nav.backLink('Back to notes'));
    if (answer.failed) {
      holder.append(heading('Clinical note'), ...extraNotices(extra));
      return unread(holder, answer.failed, nav);
    }
    const view = answer.value;
    nav.zone = view.clinicTimeZone;
    const at = (moment) => clinicTime(moment, view.clinicTimeZone);
    const note = view.note;
    const offered = view.onPanel && view.canWrite;
    const shownAgain = (shown) => nav.replace(noteScreen(noteId, { sensitive: shown }));
    const reopen = (done) => nav.redraw(done);
    // A standing state is the tag beside the title; "Signed." is said only as the answer right after signing.
    holder.append(heading('Clinical note', tag('Signed · read-only', 'success'), ...(note.sensitive ? [tag('Sensitive', 'warning')] : [])));
    holder.append(...extraNotices(extra));
    if (view.waitingProposals > 0) {
      const one = view.waitingProposals === 1;
      const waiting = notice('Awaiting review.', `${one ? 'An order or allergy' : `${view.waitingProposals} orders or allergies`} proposed from dictation.`, 'warning');
      holder.append(view.waitingReviewId
        ? withLink(waiting, one ? 'Review it' : 'Review them', () => nav.open(reviewScreen(nav, note.draftId, view.waitingReviewId, { sectionsOf, back: 'Back to note' })))
        : waiting);
    }
    if (note.sensitive) holder.append(notice('Sensitive note.', 'Your view is logged.', 'info'));

    const changeWords = (change) => muted(`${change.words} ${at(change.at)}: ${change.reason}`);
    const doc = el('div', { className: 'sc-notedoc' },
      el('dl', { className: 'record' }, el('dt', { textContent: 'Signed by' }), el('dd', { textContent: note.signer }),
        el('dt', { textContent: 'Signed' }), el('dd', {}, el('time', { dateTime: note.signedAt, textContent: at(note.signedAt) }))),
      sectionsOf(note.sections));
    if (note.sensitivityChange) doc.append(changeWords(note.sensitivityChange));
    if (offered) {
      doc.append(el('p', {}, link(note.sensitive ? 'Unmark this note as sensitive' : 'Mark this note sensitive',
        () => nav.open(sensitivityForm(nav, view, { kind: 'note' }, reopen)))));
    }
    holder.append(doc);

    // Addenda: the note never changes; each addendum is a signed text after it, oldest first.
    const addenda = el('section', { className: 'sc-sheet' }, el('h3', { textContent: 'Addenda' }));
    if (view.addenda.sensitiveHidden > 0) {
      const n = view.addenda.sensitiveHidden;
      addenda.append(withLink(notice('Sensitive addenda hidden.', `${n} ${n === 1 ? 'addendum is' : 'addenda are'} not shown.`, 'info'),
        'Show sensitive addenda', () => shownAgain(true)));
    } else if (view.addenda.sensitiveShown && !note.sensitive && view.addenda.shown.some((a) => a.sensitive)) {
      addenda.append(withLink(notice('Sensitive addenda shown.', 'Your view is logged.', 'info'), 'Hide sensitive addenda', () => shownAgain(false)));
    }
    if (!view.addenda.shown.length) {
      addenda.append(muted(view.addenda.sensitiveHidden > 0 ? 'No other addenda.' : 'No addenda.'));
    } else {
      addenda.append(el('ol', { className: 'sc-list' }, ...view.addenda.shown.map((addendum) => el('li', {},
        el('p', {}, el('strong', { textContent: addendum.byNoteAuthor ? addendum.author : `Addendum by ${addendum.author}, not the note's author` }),
          el('span', { className: 'sc-muted', textContent: ` · signed ${at(addendum.signedAt)}` }),
          ...(addendum.sensitive ? [' ', tag(addendum.sensitiveInherited ? 'Sensitive with the note' : 'Sensitive', 'warning')] : [])),
        el('p', { className: 'sc-note__text', textContent: addendum.text }),
        ...(addendum.sensitivityChange ? [changeWords(addendum.sensitivityChange)] : []),
        ...(offered && addendum.canChangeSensitivity
          ? [el('p', {}, link(addendum.sensitive ? 'Unmark as sensitive' : 'Mark sensitive',
            () => nav.open(sensitivityForm(nav, view, { kind: 'addendum', item: addendum }, reopen))))]
          : [])))));
    }
    if (!view.onPanel) addenda.append(muted('To sign an addendum, add this patient to My patients.'));
    else if (view.canWrite) addenda.append(el('p', {}, link('Add addendum', () => nav.open(addendumForm(nav, view, reopen)), 'sc-btn')));
    holder.append(addenda);

    // The visit summary: what the patient reads of this note, written for them.
    const summary = el('section', { className: 'sc-sheet' }, el('h3', { textContent: 'Visit summary' }));
    if (view.summaries.sensitiveHidden > 0) {
      const n = view.summaries.sensitiveHidden;
      summary.append(withLink(notice('Sensitive summaries hidden.', `${n} ${n === 1 ? 'visit summary is' : 'visit summaries are'} not shown.`, 'info'),
        'Show sensitive summaries', () => shownAgain(true)));
    } else if (view.summaries.sensitiveShown && !note.sensitive && view.summaries.shown.some((s) => s.sensitive)) {
      summary.append(withLink(notice('Sensitive summaries shown.', 'Your view is logged.', 'info'), 'Hide sensitive summaries', () => shownAgain(false)));
    }
    if (!view.summaries.hasStanding) summary.append(muted('No visit summary released.'));
    for (const each of view.summaries.shown) {
      const sensitiveTag = each.sensitive ? [' ', tag(each.sensitiveInherited ? 'Sensitive with the note' : 'Sensitive', 'warning')] : [];
      const item = el('div', {});
      item.dataset.summary = each.withdrawnAt ? 'withdrawn' : 'standing';
      item.append(each.withdrawnAt
        ? el('p', { className: 'sc-muted' }, `Released by ${each.releasedBy}, ${at(each.releasedAt)}. `, el('strong', { textContent: `Withdrawn by ${each.withdrawnBy}` }),
          ` · ${at(each.withdrawnAt)}: ${each.withdrawnReason}`, ...sensitiveTag)
        : el('p', {}, el('strong', { textContent: `Released to the patient by ${each.releasedBy}` }),
          el('span', { className: 'sc-muted', textContent: ` · ${at(each.releasedAt)}` }), ...sensitiveTag));
      item.append(el('div', { className: 'sc-notedoc' }, summaryParts(each)));
      if (each.sensitivityChange) item.append(changeWords(each.sensitivityChange));
      if (offered) {
        const offers = [];
        if (!each.withdrawnAt) offers.push(link('Withdraw visit summary…', () => nav.open(withdrawForm(nav, view, each, reopen))));
        if (each.canChangeSensitivity) {
          if (offers.length) offers.push(' · ');
          offers.push(link(each.sensitive ? 'Unmark as sensitive' : 'Mark sensitive',
            () => nav.open(sensitivityForm(nav, view, { kind: 'summary', item: each }, reopen))));
        }
        if (offers.length) item.append(el('p', {}, ...offers));
      }
      summary.append(item);
    }
    if (!view.onPanel) summary.append(muted('To write a visit summary, add this patient to My patients.'));
    else if (view.canWrite && !view.summaries.hasStanding) summary.append(el('p', {}, link('Write visit summary', () => nav.open(summaryForm(nav, view, reopen)), 'sc-btn')));
    holder.append(summary);
  };
  return draw;
}

// A note's sections, read-only, under the headings it was written with; one with nothing in it tagged "Left empty", as
// the editor's conflict and the review tag it (a draft's, on Confirm signature and Discard draft).
export function sectionsOf(sections) {
  const part = el('section', { className: 'sc-note' });
  if (sections.length && sections[0].title === 'History') part.append(muted('Earlier format: History, Assessment and Plan.'));
  for (const section of sections) {
    part.append(el('h3', { textContent: section.title }), section.text?.trim()
      ? el('p', { className: 'sc-note__text', textContent: section.text })
      : el('p', { className: 'sc-note__text' }, tag('Left empty')));
  }
  return part;
}

// A visit summary's three parts, a withdrawn one struck through.
export function summaryParts(summary) {
  const part = el('section', { className: 'sc-note' });
  const parts = [['What we talked about', summary.talkedAbout], ['What we found', summary.found], ['What happens next', summary.nextSteps]];
  for (const [title, text] of parts) {
    part.append(el('h3', { textContent: title }), summary.withdrawnAt
      ? el('p', { className: 'sc-note__text sc-muted' }, el('s', { textContent: text }))
      : el('p', { className: 'sc-note__text', textContent: text }));
  }
  return part;
}

// A draft as the server has it, to sign: Confirm signature, with the page's words.
export function draftScreen(draftId) {
  const draw = async (holder, extra, nav) => {
    const [answer, view] = await Promise.all([ask('notes_draft', { patient: nav.patient.id, draftId }), call('view')]);
    holder.append(nav.backLink('Back to draft'), heading('Confirm signature'), ...extraNotices(extra));
    if (answer.failed) return unread(holder, answer.failed, nav);
    const draft = answer.value;
    nav.zone = draft.clinicTimeZone;
    holder.append(el('div', { className: 'sc-notedoc' }, sectionsOf(draft.sections)));
    if (draft.signingProblems.length) {
      holder.append(notice('Not ready to sign.', draft.signingProblems.join(' '), 'danger'));
    } else if (draft.canWrite) {
      holder.append(signForm(nav, draft, view?.status?.account));
    }
  };
  return draw;
}

// Discard draft, a screen of its own as the web's Discard page: the draft as saved, what stands in the way, the
// at-the-clinic line, and Discard draft; no sign button near it.
export function discardScreen(draftId) {
  const draw = async (holder, extra, nav) => {
    const answer = await ask('notes_draft', { patient: nav.patient.id, draftId });
    holder.append(nav.backLink('Back to draft'), heading('Discard draft'), ...extraNotices(extra));
    if (answer.failed) return unread(holder, answer.failed, nav);
    const draft = answer.value;
    nav.zone = draft.clinicTimeZone;
    holder.append(el('div', { className: 'sc-notedoc' }, sectionsOf(draft.sections)));
    if (draft.discardAtTheClinic) {
      holder.append(notice('Read-only.', 'Discard this draft at the clinic.', 'warning'));
      return;
    }
    if (!draft.canWrite) return;
    if (draft.discardProblems.length) holder.append(notice("Can't be discarded.", draft.discardProblems.join(' '), 'danger'));
    if (draft.openDictation) holder.append(muted('The dictation waiting on this draft is discarded with it.'));
    holder.append(muted("This can't be undone."));
    const place = el('div');
    const discarding = button('Discard draft', () => busy(discarding, async () => {
      const done = await ask('notes_discard', { patient: nav.patient.id, draftId, version: draft.version });
      if (done.value || done.failed.kind === 'unknown') nav.wrote = true;
      if (done.value) return nav.fromList(null, { done: done.value.done });
      if (done.failed.kind === 'unknown') return nav.redraw({ warning: failureNotice(done.failed, 'Not discarded.') });
      place.replaceChildren(asAnswer(failureNotice(done.failed, "Can't be discarded.")) ?? '');
      focusAnswer(place);
    }), 'sc-btn sc-btn--danger');
    holder.append(place, actions(discarding, link('Cancel', () => nav.back())));
  };
  return draw;
}

// "I have reviewed this note and sign it as …", "Sensitive", and Sign note.
function signForm(nav, draft, signer) {
  const form = el('form', { className: 'sc-form sc-formcard sc-formcard--wide' });
  const place = el('div');
  const confirmed = el('input', { type: 'checkbox', name: 'confirmed' });
  const sensitive = el('input', { type: 'checkbox', name: 'sensitive' });
  const hint = el('p', { className: 'sc-field__hint', id: `note-sensitive-hint-${draft.id}`, textContent: 'Views are logged.' });
  sensitive.setAttribute('aria-describedby', hint.id);
  const signing = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'Sign note' });
  form.append(place,
    el('label', { className: 'sc-check' }, confirmed, ` I have reviewed this note and sign it${signer ? ` as ${signer}` : ''}.`),
    el('label', { className: 'sc-check' }, sensitive, ' Sensitive'), hint,
    muted("This can't be undone."), signing);
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    void busy(signing, async () => {
      const done = await ask('notes_sign', { patient: nav.patient.id, draftId: draft.id, version: draft.version, confirmed: confirmed.checked, sensitive: sensitive.checked });
      if (done.value || done.failed.kind === 'unknown') nav.wrote = true;
      if (done.value || done.failed.kind === 'unknown') {
        for (const control of form.elements) control.disabled = true;
      }
      if (done.value) return nav.fromList(noteScreen(done.value.noteId, { sensitive: sensitive.checked }), { done: 'Signed.' });
      if (done.failed.kind === 'unknown') return nav.redraw({ warning: failureNotice(done.failed, 'Not signed.') });
      // A box to tick: the cursor there, its words announced; anything else, the answer, with the focus.
      const shown = failureNotice(done.failed, 'Not signed.');
      if (done.failed.fields?.confirmed) {
        place.replaceChildren(shown ?? '');
        confirmed.focus();
      } else {
        place.replaceChildren(asAnswer(shown) ?? '');
        focusAnswer(place);
      }
    });
  });
  return form;
}
