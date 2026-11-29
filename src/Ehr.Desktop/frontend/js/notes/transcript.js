// What the web's Review page shows of a dictation before "Accept" (src/Ehr.Design/wwwroot/js/dictation-view.js), in its
// words, for the desktop's Review screen (review.js): the transcript with its unclear passages marked, and who said each
// passage of a recorded visit; each field's warnings and who said its words, or why it was left empty; and the
// instructions not carried over. Moving to a field's warning, or to an instruction, highlights its words in the
// transcript, as on the page. Everything goes in as text. Imports only what is after it in main.js's list.

import { el } from '../dom.js';

// The page's words beside each marked passage and each code the API sends.
const unclearWords = {
  too_quiet: 'too quiet to hear clearly',
  too_noisy: 'too much background noise',
  low_confidence: "the speech model wasn't sure",
  other_language: "it wasn't heard as Spanish, so it was left out of the proposals",
};
const warningWords = {
  possible_correction: 'You may have corrected this later in the dictation. Check the highlighted words.',
  near_unclear_passage: 'A passage beside its source was hard to hear. Check the highlighted words.',
  one_field_holds_dictation: 'This section holds the whole dictation. Sort it into the sections it belongs to before accepting it.',
  ambiguous_frequency: '“Cada tercer día” can mean every other day or every third day. Check which you meant.',
  speaker_unsure: "Who said this couldn't be told with confidence. Check the highlighted words.",
  other_speaker: "Someone else in the room said this. Check that it's about the patient.",
  patients_own_words: "In the patient's own words. Reword it as your note before you accept it.",
  part_not_offered: "Part of the visit had something for this section that didn't pass the checks. Read the highlighted part.",
};
const speakerWords = { clinician: 'Clinician', patient: 'Patient', other: 'Other person', unsure: 'Unsure' };
const instructionWords = { order: 'Order', allergy_change: 'Allergy change' };
const proposalWords = { order: 'Proposed order', allergy_addition: 'Proposed allergy to add' };

// The transcript area of a review: `transcript` ({ text, segments }) drawn with its marks, `highlight(ranges)` drawing it
// again with those ranges marked as the words a field or instruction came from. `spanish`: its words are Spanish.
export function transcriptView(transcript, spanish) {
  const body = el('div', { className: 'sc-transcript__body' });
  if (spanish) body.lang = 'es';
  const unclearNote = el('p', { className: 'sc-transcript__note', textContent: 'Marked passages were unclear. Check them.', hidden: true });

  function draw(highlights = []) {
    const text = transcript?.text ?? '';
    const segments = transcript?.segments ?? [];
    const points = new Set([0, text.length]);
    for (const range of [...segments, ...highlights]) {
      points.add(Math.max(0, Math.min(text.length, range.start)));
      points.add(Math.max(0, Math.min(text.length, range.end)));
    }
    const sorted = [...points].sort((a, b) => a - b);
    // A recorded visit's transcript is a paragraph a turn, each led by who said it; a dictation's, one paragraph.
    const turns = segments.some((s) => s.speaker);
    const paragraphs = [];
    let paragraph = el('p');
    let speaker = null;
    // The segments are in order and apart: the one a slice is in, if any, is the first that doesn't end before it.
    let k = 0;
    for (let i = 0; i + 1 < sorted.length; i++) {
      const [from, to] = [sorted[i], sorted[i + 1]];
      while (k < segments.length && segments[k].end <= from) k++;
      const segment = segments[k]?.start <= from && to <= segments[k].end ? segments[k] : undefined;
      if (turns && !segment && !text.slice(from, to).trim()) {
        let next = k;
        while (next < segments.length && segments[next].start < to) next++;
        if (speaker !== null && segments[next]?.speaker === speaker) paragraph.append(' ');
        continue;
      }
      if (turns && segment && segment.speaker !== speaker) {
        if (paragraph.childNodes.length > 0) paragraphs.push(paragraph);
        speaker = segment.speaker;
        paragraph = el('p', { className: 'sc-transcript__turn' }, el('span', { className: 'sc-transcript__speaker', textContent: speakerWords[speaker] ?? 'Unsure' }), ' ');
      }
      let node = document.createTextNode(text.slice(from, to));
      if (segment?.unclear) {
        const why = `Say this again: ${unclearWords[segment.unclear] ?? 'it may be wrong'}.`;
        const mark = el('mark', { className: 'sc-transcript__unclear' }, node);
        if (spanish) {
          // The explanation is English and the words Spanish: the title goes on an English wrapper.
          mark.lang = 'es';
          node = el('span', { lang: 'en', title: why }, mark);
        } else {
          mark.title = why;
          node = mark;
        }
      } else if (segment && segment.final === false) {
        node = el('span', { className: 'sc-transcript__tentative' }, node);
      }
      if (highlights.some((h) => h.start <= from && to <= h.end)) node = el('mark', { className: 'sc-transcript__source' }, node);
      paragraph.append(node);
    }
    body.replaceChildren(...paragraphs, paragraph);
    unclearNote.hidden = !segments.some((s) => s.unclear);
  }
  draw();
  return { body, unclearNote, highlight: draw, text: transcript?.text ?? '' };
}

// Hovering or focusing `node` highlights `ranges` in the transcript; the keyboard reaches it with Tab.
export function highlightOnFocus(node, ranges, view) {
  if (!view) return node;
  node.tabIndex = 0;
  const on = () => view.highlight(ranges);
  const off = () => view.highlight();
  node.addEventListener('mouseenter', on);
  node.addEventListener('focus', on);
  node.addEventListener('mouseleave', off);
  node.addEventListener('blur', off);
  return node;
}

// What the page shows under a proposed field before its buttons: for one awaiting review, who said its words (a recorded
// visit's) and each warning; for one left empty, why. `proposed`: the result's field ({ status, sources, warnings,
// reasons }), or none.
export function fieldNotes(proposed, view) {
  if (proposed?.status === 'pending') {
    const notes = [];
    const saidBy = [...new Set((proposed.sources ?? []).map((source) => source.speaker).filter(Boolean))];
    if (saidBy.length) notes.push(el('p', { className: 'sc-proposal__message', textContent: `Said by: ${saidBy.map((who) => speakerWords[who] ?? 'Unsure').join(', ')}.` }));
    for (const warning of proposed.warnings ?? []) notes.push(highlightOnFocus(warningNote(warning.code), [warning], view));
    return notes;
  }
  if (proposed?.status === 'empty') {
    return [el('p', { className: 'sc-proposal__message', textContent: (proposed.reasons ?? []).includes('not_dictated')
      ? 'Nothing was dictated for this field.'
      : "No suggestion. What was proposed didn't pass the automatic checks." })];
  }
  return [];
}

function warningNote(code) {
  const words = warningWords[code] ?? 'Check this field against the transcript.';
  const note = el('p', { className: 'sc-proposal__warning' });
  const spanish = code === 'ambiguous_frequency' ? 'Cada tercer día' : null;
  if (!spanish) {
    note.textContent = words;
    return note;
  }
  const at = words.indexOf(spanish);
  note.append(words.slice(0, at), el('span', { lang: 'es', textContent: spanish }), words.slice(at + spanish.length));
  return note;
}

// "Not carried over": each instruction to order something or change the allergy list that no field carries, less those
// the review lists apart as proposed orders and allergies, quoted from the transcript, or, where its words are read only
// at the clinic, saying so. None: nothing to show.
export function notCarriedOver(result, view, { spanish, wordsAtTheClinic, listedApart }) {
  const proposed = new Map((result?.proposals ?? []).map((proposal) => [`${proposal.start}:${proposal.end}`, proposal.kind]));
  // As the page: left out only when the review lists them apart (it has proposed orders and allergies to show); otherwise
  // listed here, marked as proposed.
  const items = (result?.notCarriedOver ?? []).filter((item) => !(listedApart && proposed.has(`${item.start}:${item.end}`)));
  if (!items.length) return null;
  const text = view?.text ?? '';
  return el('section', { className: 'sc-notice sc-notice--warning' },
    el('h3', { textContent: 'Not carried over' }),
    el('p', { textContent: 'Place any that still apply yourself.' }),
    el('ul', {}, ...items.map((item) => {
      const quoted = wordsAtTheClinic ? 'Its words can be read only at the clinic.' : `“${text.slice(item.start, item.end)}”`;
      const kind = proposed.get(`${item.start}:${item.end}`);
      const li = el('li', {}, el('strong', { textContent: `${(kind ? proposalWords[kind] : instructionWords[item.reason]) ?? 'Instruction'}: ` }),
        spanish && !wordsAtTheClinic ? el('span', { lang: 'es', textContent: quoted }) : quoted);
      if (item.speaker === 'unsure') li.append(" Said in a passage whose speaker couldn't be told.");
      return highlightOnFocus(li, [item], view);
    })));
}

// The page's line under the transcript: how the fields were proposed, or why they couldn't be; then, as the page's
// review script puts it, a review completed, or one with nothing to review. `proposals`: the review's proposed fields.
export function sortMessage(result, state, proposals) {
  if (state === 'completed' && proposals.length > 0) return 'Review complete. Continue to the note to edit or sign.';
  if (result?.sorting === 'done' && proposals.length === 0) return 'No usable proposals. Continue to the note to write it yourself.';
  if (!result) return '';
  if (result.sorting === 'pending') return 'Proposing the fields…';
  if (result.sorting === 'unavailable') return result.message || "The fields couldn't be sorted, so the transcript is kept as plain text.";
  return 'Each proposed field is awaiting your review.';
}

// A field with no proposal, tagged as the page tags it from the result: left empty, the fields still being proposed,
// not sorted, or not dictated yet. With no result, the words the server gave.
export function unproposedWords(result, name, given) {
  if (!result) return given;
  const proposed = result.fields?.[name];
  if (proposed?.status === 'pending') return 'Awaiting review';
  if (proposed?.status === 'empty') return 'Left empty';
  if (result.sorting === 'pending') return 'Proposing…';
  return result.sorting === 'unavailable' ? 'Not sorted' : 'Not dictated yet';
}
