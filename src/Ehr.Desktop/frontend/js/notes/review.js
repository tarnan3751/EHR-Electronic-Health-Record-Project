// A dictation's review, as the web's Review page shows it (Notes/Review): the transcript, each proposed field to accept,
// edit or reject, the orders and allergies the dictation proposes, and "Add approved fields and continue to note"; for a
// recorded visit, "Reject every proposal and delete the conversation", and, while its transcript is kept, decisions at
// the clinic only. Each change goes through the Rust side (notes.rs) once, and the screen is drawn from its answer; a
// change not confirmed reloads the review. Nothing of it is kept on this computer. Retrieving a dictation still being
// processed is the web app's. Imports only what is after it in main.js's list.

import { ask } from '../admin/common.js';
import { openChartAction } from '../patients/actions.js';
import { clinicTime } from '../time.js';
import { actions, answerNotice, asAnswer, asLive, busy, button, el, failureNotice, focusAnswer, muted, notice, tag, title } from '../dom.js';
import { fieldNotes, highlightOnFocus, notCarriedOver, sortMessage, transcriptView, unproposedWords } from './transcript.js';
// A random (version 4) UUID, from getRandomValues, which every web view has; randomUUID needs a secure context.
function newKey() {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = [...bytes].map((b) => b.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

const tone = (state) => (state === 'pending' ? 'warning' : state === 'accepted' || state === 'edited' ? 'success' : undefined);

// The review of `reviewId` on `draftId`, in the notes screens' navigator. `sectionsOf` draws the saved note (notes.js).
export function reviewScreen(nav, draftId, reviewId, { sectionsOf, back = 'Back to draft' }) {
  let given = null;
  // The review drawn last, whose transcript a recorded visit's change keeps.
  let shown = null;
  return async (holder, extra) => {
    const ids = { patient: nav.patient.id, draftId, reviewId };
    let review = given;
    given = null;
    if (!review) {
      const answer = await ask('notes_review', ids);
      if (answer.failed) {
        holder.append(nav.backLink(back), title(2, 'Review dictated fields'), ...(extra.warning ? [asAnswer(extra.warning)] : []));
        const shown = failureNotice(answer.failed, 'Not shown.', () => nav.redraw());
        if (shown) holder.append(shown);
        return;
      }
      review = answer.value;
    }
    shown = review;
    draw(holder, review, extra);
  };

  // A change's answer: finished, back to the draft, drawn again, saying so (`finished`: "Review finished." and the
  // rest); otherwise the review as it now stands, from the answer, with `done` said when given ("Proposal dismissed.").
  // Only for this review still shown and not being left (its ticket): an answer after "Back to draft" does nothing. A
  // recorded visit's answer has no transcript, as the page's decision answers have none: the one shown stays. The
  // answer takes the focus (the navigator's show, or here for a refusal).
  async function change(command, args, place, state, { finished = null, done: doneWords = null } = {}) {
    const fresh = nav.ticket();
    const done = await ask(command, { patient: nav.patient.id, draftId, reviewId, ...args });
    if (!fresh()) return undefined;
    if (done.value?.finished) return nav.back(finished ? { done: finished } : {});
    if (done.value) {
      const next = done.value.review;
      given = next.ambient && shown?.ambient && next.transcript == null && next.transcriptKept && !next.decideAtTheClinic
        ? { ...next, transcript: shown.transcript, conversation: shown.conversation }
        : next;
      return nav.redraw(doneWords ? { done: doneWords } : {});
    }
    if (done.failed.kind === 'unknown') return nav.redraw({ warning: failureNotice(done.failed, state) });
    place.replaceChildren(asAnswer(failureNotice(done.failed, state)) ?? '');
    focusAnswer(place);
  }

  function draw(holder, review, extra) {
    const place = el('div');
    const at = (moment) => clinicTime(moment, review.clinicTimeZone);
    const open = review.state === 'pending' && !review.signed && !review.decideAtTheClinic && review.canWrite;
    holder.append(nav.backLink(back),
      title(2, review.ambient ? 'Review the note drafted from the visit' : 'Review dictated fields'),
      ...(extra.done ? [answerNotice(extra.done, '', 'success')] : []),
      ...(extra.warning ? [asAnswer(extra.warning)] : []), place);
    if (review.ambient) {
      holder.append(notice("Patient's own words.", 'Reword Subjective as your note before accepting it.', 'info'));
      if (review.decideAtTheClinic) holder.append(notice('Read-only.', 'Finish this review at the clinic.', 'warning'));
    }
    if (review.state === 'recording' && !review.signed) {
      holder.append(review.ambient
        ? notice('Not drafted yet.', `Visit recorded ${at(review.createdAt)}. Retrieve its draft in the web app, or discard it.`, 'warning')
        : notice('Not ready for review.', 'Retrieve the dictation in the web app, or discard it.', 'warning'));
      if (review.canWrite) {
        const discard = button(review.ambient ? 'Discard the visit' : 'Discard dictation',
          () => busy(discard, () => change('notes_discard_review', {}, place, 'Not discarded.',
            { finished: review.ambient ? 'Visit discarded.' : 'Dictation discarded.' })), 'sc-btn sc-btn--danger');
        holder.append(actions(discard));
      }
    }
    if (review.signed) {
      holder.append(notice('Signed.', review.chartProposals.some((p) => p.waiting) ? 'Proposed orders and allergies below can still be opened or dismissed.' : '', 'info'));
    }
    if (review.translated) {
      holder.append(notice('Translated from Spanish.', 'Check each English sentence against the Spanish before accepting it.', 'info'),
        el('details', {}, el('summary', { textContent: 'More about the translation checks' }), el('ul', {},
          el('li', { textContent: 'They cover numbers, doses, units, dates, medicine names, sides, routes, how often, what changes and negations.' }),
          el('li', { textContent: "They don't check the meaning of every word." }))));
    }
    const proposals = review.fields.filter((field) => field.proposalId);
    const progress = el('p', { className: 'sc-status', textContent: `${proposals.filter((f) => f.state !== 'pending').length} of ${proposals.length} ${proposals.length === 1 ? 'proposal' : 'proposals'} reviewed.` });
    progress.setAttribute('role', 'status');
    holder.append(progress);

    // The transcript, as the page draws it (its unclear passages marked, and a visit's speakers), or what is said in its
    // place; then how the fields were proposed, and what wasn't carried over.
    const source = review.transcript == null ? null
      : review.ambient ? review.conversation : review.result?.transcript;
    const view = source ? transcriptView(source, review.translated) : null;
    holder.append(el('section', { className: 'sc-transcript' },
      el('div', { className: 'sc-transcript__head' }, el('h3', { className: 'sc-transcript__title', textContent: review.translated ? 'Original transcript, in Spanish' : 'Original transcript' })),
      view ? view.body : el('div', { className: 'sc-transcript__body' }, review.transcript != null
        ? Object.assign(el('p', { textContent: review.transcript }), review.translated ? { lang: 'es' } : {})
        : el('p', { className: 'sc-transcript__placeholder', textContent: review.transcriptNote ?? '' })),
      ...(view ? [view.unclearNote] : [])));
    const said = sortMessage(review.result, review.state, proposals);
    if (said) holder.append(el('p', { className: 'sc-status', textContent: said }));
    const notCarried = notCarriedOver(review.result, view,
      { spanish: review.translated, wordsAtTheClinic: review.decideAtTheClinic, listedApart: review.chartProposals.length > 0 });
    if (notCarried) holder.append(notCarried);

    // The proposed fields.
    const list = el('dl', { className: 'sc-proposals' });
    for (const field of review.fields) list.append(fieldItem(review, field, open, place, view));
    holder.append(el('section', { className: 'sc-sheet' }, el('h3', { textContent: 'Proposed fields' }), list));

    if (review.chartProposals.length) {
      holder.append(el('section', { className: 'sc-sheet' }, el('h3', { textContent: 'Proposed orders and allergies' }),
        el('ol', { className: 'sc-proposals' }, ...review.chartProposals.map((proposal) => chartItem(review, proposal, place, at)))));
    } else if (review.translated) {
      holder.append(el('section', { className: 'sc-sheet' }, el('h3', { textContent: 'Proposed orders and allergies' }),
        el('p', { className: 'sc-prose', textContent: 'None from a Spanish dictation. Any you dictated are under “Not carried over”.' })));
    }
    holder.append(el('details', {}, el('summary', { textContent: 'Saved note' }), sectionsOf(review.saved)));

    if (open && review.ambient && proposals.some((f) => f.state === 'pending')) {
      const rejectAll = button('Reject every proposal and delete the conversation',
        () => busy(rejectAll, () => change('notes_finish_review', { how: 'reject-all', version: review.version, append: false }, place, 'Not saved.',
          { finished: 'Proposals rejected.' })),
        'sc-btn sc-btn--danger sc-btn--wraps');
      holder.append(actions(rejectAll));
    }
    if (open) {
      const append = el('input', { type: 'checkbox', name: 'append' });
      const complete = el('button', { type: 'button', className: 'sc-btn sc-btn--primary', textContent: 'Add approved fields and continue to note',
        disabled: proposals.some((f) => f.state === 'pending') });
      complete.addEventListener('click', () => busy(complete,
        () => change('notes_finish_review', { how: 'complete', version: review.version, append: append.checked }, place, 'Not saved.',
          { finished: 'Review finished.' })));
      holder.append(el('div', { className: 'sc-form sc-formcard sc-formcard--wide' },
        el('label', { className: 'sc-check' }, append, ' Add approved values after existing text'), complete));
    } else if (review.state !== 'recording' || review.signed) {
      holder.append(el('p', {}, button('Continue to note', () => nav.back({}), 'sc-btn')));
    }
  }

  // One proposed field: its value (each translated sentence beside its Spanish), and, while it waits, Accept, Reject and
  // Edit; then what was approved.
  function fieldItem(review, field, open, place, view) {
    const item = el('div', { className: 'sc-proposal' });
    item.dataset.field = field.field;
    const words = field.proposalId ? field.stateWords : unproposedWords(review.result, field.field, field.stateWords);
    item.append(el('dt', { className: 'sc-proposal__head' }, el('span', { className: 'sc-proposal__field', textContent: field.label }), ' ', tag(words, tone(field.state))));
    // As the page: the value, and while it waits its buttons, show the words it came from in the transcript when focused.
    const sources = review.result?.fields?.[field.field]?.sources ?? [];
    const value = el('dd', {}, field.statements.length
      ? el('ol', { className: 'sc-translation' }, ...field.statements.map((s) => el('li', { className: 'sc-translation__pair' },
        el('p', { className: 'sc-translation__check', textContent: 'Translated from Spanish. Check it against the Spanish beside it.' }),
        el('p', { className: 'sc-translation__english', textContent: s.english }),
        el('p', { className: 'sc-translation__spanish' }, 'You said: ', el('span', { lang: 'es', textContent: `“${s.spanish}”` })))))
      : (field.originalValue ?? ''));
    item.append(field.state === 'pending' && view && !field.statements.length ? highlightOnFocus(value, sources, view) : value);
    // What the page shows before the buttons: who said it, each warning, or why it was left empty.
    const notes = fieldNotes(review.result?.fields?.[field.field], view);
    if (notes.length) item.append(el('dd', {}, ...notes));
    if (field.state === 'pending' && open) {
      // One key for this field's decision while it is shown: a retry is the same decision.
      const key = newKey();
      const decide = (decision, editedValue, control) => busy(control, () => change('notes_decide',
        { version: review.version, decision: { proposalId: field.proposalId, decisionKey: key, decision, editedValue } }, place, 'Not saved.'));
      const buttons = [];
      if (!review.transcriptGone) {
        const accept = button(`${review.translated ? 'Accept translated' : 'Accept'} ${field.field}`, () => decide('accepted', null, accept));
        buttons.push(accept);
      }
      const reject = button(`Reject ${field.field}`, () => decide('rejected', null, reject));
      buttons.push(reject);
      const id = `edited-${field.field}-${field.proposalId}`;
      const area = el('textarea', { className: 'sc-field__input', id, rows: 5, value: review.transcriptGone ? '' : (field.originalValue ?? '') });
      const hint = review.transcriptGone
        ? [el('p', { className: 'sc-field__hint', id: `${id}-hint`, textContent: "Write it as your own note: with the visit's transcript deleted, the words offered can't go in as they are." })]
        : [];
      if (hint.length) area.setAttribute('aria-describedby', `${id}-hint`);
      const approve = button(`Approve edited ${field.field}`, () => decide('edited', area.value, approve));
      const controls = el('dd', { className: 'sc-proposal__controls' }, el('div', { className: 'sc-actions' }, ...buttons),
        el('details', {}, el('summary', { textContent: `Edit ${field.field}` }), el('div', { className: 'sc-stack' },
          el('div', { className: 'sc-field sc-field--wide' }, el('label', { htmlFor: id, textContent: `Corrected ${field.field}` }), ...hint, area),
          el('div', { className: 'sc-actions' }, approve))));
      if (view) {
        for (const control of controls.querySelectorAll('button, textarea, summary')) {
          control.addEventListener('focus', () => view.highlight(sources));
          control.addEventListener('blur', () => view.highlight());
        }
      }
      item.append(controls);
    }
    item.append(el('dd', { className: 'sc-proposal__approved',
      textContent: field.state === 'rejected' ? 'Rejected.' : field.approvedValue ?? '' }));
    return item;
  }

  // An order or allergy the dictation proposes: as heard, what was heard after it, its warnings while it waits; opened in
  // its form (the order or chart-entry screens, when the app has them; otherwise in the web app) or dismissed.
  function chartItem(review, proposal, place, at) {
    const item = el('li', { className: 'sc-proposal' });
    item.append(el('p', { className: 'sc-proposal__head' }, el('span', { className: 'sc-proposal__field', textContent: proposal.kindWords }), ' ',
      tag(proposal.stateWords, proposal.waiting ? 'warning' : proposal.stateWords === 'Dismissed' ? '' : 'success')),
    el('p', { className: 'sc-proposal__value' }, el('span', { className: 'sc-proposal__field', textContent: 'As heard:' }), ` ${proposal.before}`,
      el('mark', { className: 'sc-transcript__source', textContent: proposal.words }), proposal.after));
    if (proposal.heardAfter) {
      item.append(el('p', { className: 'sc-proposal__value' }, el('span', { className: 'sc-proposal__field', textContent: 'Heard after it:' }), ` ${proposal.heardAfter}`));
    }
    for (const warning of proposal.warnings) item.append(el('p', { className: 'sc-proposal__warning', textContent: warning }));
    if (proposal.decidedAt) {
      item.append(el('p', { className: 'sc-proposal__message', textContent: `${proposal.stateWords} ${at(proposal.decidedAt)}.` }));
    } else if (review.canWrite) {
      const where = el('span');
      const openIt = button(proposal.isOrder ? 'Open in the order form' : 'Open in the allergy form', () => {
        const opened = proposal.isOrder
          ? openChartAction('order-from-proposal', { proposal: proposal.id })
          : openChartAction('entry-from-proposal', { proposal: proposal.id, list: 'allergies' });
        if (!opened) where.replaceChildren(asLive(muted(`Open it in the web app's ${proposal.isOrder ? 'order' : 'allergy'} form.`), 'info'));
      });
      const dismiss = button('Dismiss proposal', () => busy(dismiss, () => change('notes_dismiss_proposal', { proposalId: proposal.id }, place, 'Not saved.',
        { done: 'Proposal dismissed.' })), 'sc-btn sc-btn--quiet');
      item.append(actions(openIt, dismiss), where);
    }
    return item;
  }
}
