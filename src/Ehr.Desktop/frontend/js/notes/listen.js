// Listening to a visit into a draft, as the web's Listen page does it (Areas/Clinical/Pages/Patients/Listen and
// js/ambient.js), at the clinic only: the consent first, read aloud and confirmed, before the microphone opens; then the
// visit recorded in the web view's own format (never a fixed one: the server normalizes it), sent in 5-second chunks as
// it goes, with Pause, Stop and draft the note, and Stop and discard; then who each voice is; then the note drafted into
// a review, which opens. Each step goes through the Rust side (notes.rs), which the server refuses off the clinic's
// network before anything reaches the service. Nothing of the visit is kept on this computer. Leaving before the voices
// are named discards it, as leaving the web page does; once they are, the draft keeps it, to retrieve from its review.
// Imports only what is after it in main.js's list.

import { ask, announced, failureNotice } from '../admin/common.js';
import { holdLock } from '../charts/recording.js';
import { el, notice } from '../dom.js';

const CHUNK_MS = 5000;
const WARN_QUIET = 240;
const QUIET = 300;
const ROLE_WORDS = { clinician: 'Me', patient: 'The patient', other: 'Someone else in the room', unsure: "I can't tell" };
// As AmbientApi.MaxVoices.
const MOST_VOICES = 9;
const STATEMENT = '“I\'d like SwiftChart to listen to our conversation to help me write today\'s note. The recording is deleted as soon as it\'s turned into text. I check everything before it goes in your record. The text is deleted once I\'ve checked it, or after a week at the latest, except what it suggested for the note. You can say no, or ask me to stop at any time, and your care won\'t change either way. Is that all right with you?”';

const minutes = (seconds) => {
  const whole = Math.max(0, Math.floor(seconds));
  return `${Math.floor(whole / 60)}:${String(whole % 60).padStart(2, '0')}`;
};

// The Listen screen for `draftId` at `version`, in the notes screens' navigator. `openReview(reviewId)` opens the visit's
// review once it is drafted.
export function listenScreen(nav, draftId, version, { openReview }) {
  return async (holder) => {
    const ids = { patient: nav.patient.id };
    const status = el('p', { className: 'sc-status' });
    status.setAttribute('role', 'status');
    status.setAttribute('aria-live', 'polite');
    const say = (text, tone) => {
      status.replaceChildren(tone ? announced(notice(text.split('. ')[0] + '.', text.split('. ').slice(1).join('. '), tone), tone) : text);
    };
    let visit = null;

    // The consent, before anything is recorded.
    const consent = el('form', { className: 'sc-form sc-form--wide sc-formcard sc-formcard--wide' });
    const radio = (name, value, words) => {
      const input = el('input', { type: 'radio', name, value, required: true });
      return el('label', { className: 'sc-check' }, input, ` ${words}`);
    };
    const agreed = el('input', { type: 'checkbox', name: 'agreed', required: true });
    const startButton = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'Start listening' });
    consent.append(el('h3', { tabIndex: -1, textContent: 'Consent' }), el('p', { textContent: 'Read this to everyone who will speak:' }),
      el('blockquote', { className: 'sc-notice sc-notice--info' }, el('p', { textContent: STATEMENT })),
      el('details', {}, el('summary', { textContent: 'More about consent' }), el('ul', {},
        el('li', { textContent: "For a child, ask a parent or guardian, and the child too if they're old enough to understand." }),
        el('li', { textContent: "For anyone else who can't agree, ask the person who decides for them. A portal proxy can't agree for them." }),
        el('li', { textContent: 'English only. Not for a visit in another language or through an interpreter.' }))),
      el('fieldset', { className: 'sc-stack' }, el('legend', { textContent: 'Who will speak' }),
        radio('speakers', '2', 'The patient and me'), radio('speakers', '3', 'The patient, me and one other person')),
      el('fieldset', { className: 'sc-stack' }, el('legend', { textContent: 'Who agreed for the patient' }),
        radio('givenBy', 'patient', 'The patient'), radio('givenBy', 'representative', 'A parent, guardian or legal representative')),
      el('label', { className: 'sc-check' }, agreed, ' Everyone who will speak has agreed, aloud, to this visit being recorded to draft the note.'),
      el('div', { className: 'sc-actions' }, startButton));

    // Listening: the clock, Pause, Stop and draft, Stop and discard.
    const clock = el('p', { className: 'sc-status' });
    const pauseButton = el('button', { type: 'button', className: 'sc-btn', textContent: 'Pause listening' });
    const stopButton = el('button', { type: 'button', className: 'sc-btn sc-btn--primary', textContent: 'Stop and draft the note' });
    const discardButton = el('button', { type: 'button', className: 'sc-btn sc-btn--danger', textContent: 'Stop and discard' });
    const capture = el('section', { className: 'sc-formcard sc-formcard--wide', hidden: true },
      el('h3', { textContent: 'Listening to the visit' }), clock, el('div', { className: 'sc-actions' }, pauseButton, stopButton, discardButton),
      el('p', { className: 'sc-muted sc-prose', textContent: 'If someone else comes in, pause until they agree or leave. If the patient changes their mind, select Stop and discard.' }));

    // Who is speaking.
    const voicesArea = el('div', { className: 'sc-stack' });
    const draftButton = el('button', { type: 'button', className: 'sc-btn sc-btn--primary', textContent: 'Draft the note', disabled: true });
    const discardRecording = el('button', { type: 'button', className: 'sc-btn sc-btn--danger', textContent: 'Discard the recording' });
    const hint = el('p', { className: 'sc-field__hint', id: `listen-draft-hint-${draftId}`, textContent: 'Name every voice to draft the note.' });
    draftButton.setAttribute('aria-describedby', hint.id);
    const twoOnly = el('p', { hidden: true, textContent: 'Any other voice can only be “I can\'t tell”: you said only the patient and you would speak.' });
    const speakersArea = el('section', { className: 'sc-formcard sc-formcard--wide', hidden: true },
      el('h3', { tabIndex: -1, textContent: 'Who is speaking' }), twoOnly, voicesArea, el('div', { className: 'sc-actions' }, draftButton, discardRecording), hint);

    holder.append(nav.backLink('Back to draft'), el('h2', { tabIndex: -1, textContent: 'Listen to the visit' }), consent, status, capture, speakersArea);

    // Leaving before the voices are named discards the visit, as leaving the web page does.
    nav.guard = async () => {
      if (visit && !visit.handedOff && !visit.ended) await end('Discarded. Nothing recorded was kept.');
      return true;
    };

    const recorded = () => (visit.recordedMs + (visit.resumedAt ? Date.now() - visit.resumedAt : 0)) / 1000;
    const tick = () => {
      if (!visit || visit.ended) return;
      clock.textContent = visit.paused
        ? `Paused at ${minutes(recorded())} of ${minutes(visit.session.maxSeconds)}.`
        : `Recording the visit: ${minutes(recorded())} of ${minutes(visit.session.maxSeconds)}.`;
      if (!visit.paused && recorded() >= visit.session.maxSeconds) stopAndDraft(`Listening stopped at its ${Math.round(visit.session.maxSeconds / 60)}-minute limit. Transcribing the visit.`);
    };

    consent.addEventListener('submit', async (event) => {
      event.preventDefault();
      if (!consent.reportValidity()) return;
      const form = new FormData(consent);
      startButton.disabled = true;
      const started = await ask('notes_listen_start', { ...ids, draftId, version, speakers: Number(form.get('speakers')), givenBy: form.get('givenBy'), agreed: agreed.checked });
      if (!started.value) {
        startButton.disabled = false;
        status.replaceChildren(failureNotice(started.failed, 'Not started.') ?? '');
        return;
      }
      if (started.value.state !== 'recording') return openReview(started.value.reviewId);
      let stream;
      try {
        stream = await navigator.mediaDevices.getUserMedia({ audio: true });
      } catch {
        visit = { session: started.value, ended: false };
        await end('The microphone couldn\'t be started, so nothing was recorded.');
        startButton.disabled = false;
        return;
      }
      const own = { session: started.value, consented: Number(form.get('speakers')), stream, queue: [], nextSeq: 0, sending: false, paused: false,
        stopping: false, stopped: false, ended: false, handedOff: false, recordedMs: 0, resumedAt: Date.now(), retryMs: 1000, warned: false };
      visit = own;
      // No format named: the web view records its own, and the server decodes it.
      const recorder = new MediaRecorder(stream);
      own.recorder = recorder;
      recorder.addEventListener('dataavailable', ({ data }) => {
        if (data?.size && !own.ended && !own.stopped) {
          own.queue.push({ seq: own.nextSeq++, blob: data, type: data.type || recorder.mimeType });
          void pump(own);
        }
      });
      recorder.addEventListener('stop', () => {
        own.stopped = true;
        stream.getTracks().forEach((track) => track.stop());
        holdLock(false);
        if (!own.ended) void pump(own);
      });
      recorder.start(CHUNK_MS);
      holdLock(true);
      own.clock = setInterval(tick, 1000);
      consent.hidden = true;
      capture.hidden = false;
      tick();
      say('Listening. The visit is being recorded.');
      stopButton.focus();
    });

    // The chunks, in order, one at a time; none while paused. A chunk not confirmed is sent again; one the server already
    // has is skipped, from the chunk it says to send next.
    async function pump(own) {
      if (own.sending || own.ended || own.paused) return;
      own.sending = true;
      try {
        while (own.queue.length && !own.ended && !own.paused) {
          const chunk = own.queue[0];
          const bytes = Array.from(new Uint8Array(await chunk.blob.arrayBuffer()));
          const sent = await ask('notes_listen_audio', { ...ids, sessionId: own.session.sessionId, seq: chunk.seq, mediaType: chunk.type, audio: bytes });
          if (own !== visit || own.ended) return;
          if (sent.value) {
            own.queue.shift();
            own.retryMs = 1000;
            heard(sent.value);
            continue;
          }
          const from = /from chunk (\d+)/.exec(sent.failed.words ?? '');
          if (sent.failed.kind === 'refused' && from) {
            own.queue = own.queue.filter((waiting) => waiting.seq >= Number(from[1]));
            continue;
          }
          if (sent.failed.kind === 'unreachable' || sent.failed.kind === 'unknown') {
            say('Connection lost. Still recording here.', 'warning');
            setTimeout(() => pump(own), own.retryMs);
            own.retryMs = Math.min(own.retryMs * 2, 10000);
            return;
          }
          if (sent.failed.kind === 'stopped') return;
          await end(sent.failed.words || 'This listening has ended. Nothing more is sent.');
          return;
        }
      } finally {
        own.sending = false;
      }
      if (own.stopping && own.stopped && !own.queue.length && !own.ended) await finish(own);
    }

    function heard(received) {
      const quiet = received.quietSeconds ?? 0;
      if (quiet >= QUIET) stopAndDraft('Stopped. Nobody has spoken for 5 minutes. Say who each voice is to draft the note.');
      else if (quiet >= WARN_QUIET && !visit.warned) {
        visit.warned = true;
        say('Nobody has spoken for 4 minutes. Listening stops in a minute unless someone speaks.', 'warning');
      } else if (quiet < WARN_QUIET && visit.warned) {
        visit.warned = false;
        say('Someone spoke, so listening carries on.');
      }
    }

    pauseButton.addEventListener('click', () => {
      if (!visit || visit.ended || visit.stopping) return;
      if (!visit.paused) {
        visit.paused = true;
        visit.recordedMs += Date.now() - visit.resumedAt;
        visit.resumedAt = 0;
        visit.recorder.pause();
        visit.stream.getAudioTracks().forEach((track) => { track.enabled = false; });
        pauseButton.textContent = 'Resume listening';
        say('Paused. Nothing is being recorded.');
      } else {
        visit.paused = false;
        visit.resumedAt = Date.now();
        visit.stream.getAudioTracks().forEach((track) => { track.enabled = true; });
        visit.recorder.resume();
        pauseButton.textContent = 'Pause listening';
        say('Listening again.');
        void pump(visit);
      }
      tick();
    });

    function stopAndDraft(message) {
      if (!visit || visit.stopping || visit.ended) return;
      visit.stopping = true;
      visit.paused = false;
      clearInterval(visit.clock);
      capture.hidden = true;
      say(message || 'Stopped. Transcribing the visit. This takes about a minute.');
      if (visit.recorder.state !== 'inactive') visit.recorder.stop();
      else void pump(visit);
    }
    stopButton.addEventListener('click', () => stopAndDraft());
    discardButton.addEventListener('click', () => end('Discarded. Nothing recorded was kept.', true));
    discardRecording.addEventListener('click', () => end('Discarded. Nothing recorded was kept.', true));

    // A step of the visit: asked again while the service is still at it, a few times at most.
    async function step(own, name, speakers) {
      for (let attempt = 1; attempt <= 4; attempt++) {
        if (own.ended) return null;
        const answer = await ask('notes_listen_step', { ...ids, sessionId: own.session.sessionId, step: name, speakers: speakers ?? null });
        if (answer.value) return answer.value;
        if (answer.failed.kind !== 'unreachable' && answer.failed.kind !== 'problem') {
          status.replaceChildren(failureNotice(answer.failed, 'Not drafted.') ?? '');
          return null;
        }
        await new Promise((resolve) => { setTimeout(resolve, 1000 * attempt); });
      }
      say("The listening service isn't answering. Try again in a moment, or discard the recording.", 'danger');
      return null;
    }

    async function finish(own) {
      let result = await step(own, 'stop');
      while (result && result.sorting === 'pending' && !own.ended) result = await step(own, 'result');
      if (!result || own.ended) return;
      if (result.sorting !== 'awaiting_speakers') {
        say("This visit couldn't be transcribed, so it can't be drafted. Discard the recording.", 'danger');
        speakersArea.hidden = false;
        voicesArea.replaceChildren();
        return;
      }
      if ((result.speakers ?? []).length > MOST_VOICES) {
        say(`More voices than can be named (${MOST_VOICES} at most), so this visit can't be drafted. Discard the recording.`, 'danger');
        return;
      }
      showVoices(own, result);
    }

    function showVoices(own, result) {
      const text = result.transcript?.text ?? '';
      const segments = result.transcript?.segments ?? [];
      const voices = result.speakers ?? [];
      const beyond = voices.length > 2;
      voicesArea.replaceChildren(...voices.map((voice) => {
        const words = segments.filter((segment) => segment.speakerGroup === voice.group).slice(0, 3)
          .map((segment) => text.slice(segment.start, segment.end)).join(' … ');
        const id = `listen-voice-${draftId}-${voice.group}`;
        const select = el('select', { className: 'sc-field__input', id }, el('option', { value: '', textContent: 'Choose who it is' }));
        select.dataset.voice = String(voice.group);
        for (const [role, words_] of Object.entries(ROLE_WORDS)) {
          if (role === 'other' ? beyond && own.consented > 2 : role !== 'unsure' || beyond) select.append(el('option', { value: role, textContent: words_ }));
        }
        select.addEventListener('change', check);
        return el('fieldset', { className: 'sc-stack' }, el('legend', { textContent: `Voice ${voice.group}: spoke for ${minutes(voice.seconds)}` }),
          el('p', { textContent: words ? `“${words}”` : 'Nothing it said could be made out.' }),
          el('div', { className: 'sc-field' }, el('label', { htmlFor: id, textContent: `Who is voice ${voice.group}?` }), select));
      }));
      twoOnly.hidden = !(beyond && own.consented < 3);
      speakersArea.hidden = false;
      say('Say who each voice is, then select Draft the note.');
      check();
      voicesArea.querySelector('select')?.focus();
    }

    const chosen = () => [...voicesArea.querySelectorAll('select')].map((select) => [select.dataset.voice, select.value]);
    // As the API checks it: every voice, one clinician, one patient, someone else at most once, and no more named, all
    // but "I can't tell", than the consent said would speak.
    function check() {
      const roles = chosen().map(([, role]) => role);
      const count = (name) => roles.filter((role) => role === name).length;
      const complete = roles.length > 0 && roles.every((role) => role !== '') && count('clinician') === 1 && count('patient') === 1
        && count('other') <= 1 && roles.filter((role) => role !== 'unsure').length <= (visit?.consented ?? 2);
      draftButton.disabled = !complete;
      hint.hidden = complete;
      return complete;
    }

    draftButton.addEventListener('click', async () => {
      if (!check() || !visit || visit.drafting) return;
      const own = visit;
      own.drafting = true;
      draftButton.disabled = true;
      speakersArea.hidden = true;
      say("Drafting the note. Keep this screen open until it's ready.");
      let result = await step(own, 'speakers', Object.fromEntries(chosen()));
      if (!result) {
        own.drafting = false;
        speakersArea.hidden = false;
        check();
        return;
      }
      // Handed over: the draft keeps it from here, to retrieve from its review if this screen is left.
      own.handedOff = true;
      while (result && result.sorting === 'pending' && !own.ended) result = await step(own, 'result');
      if (!result) return;
      for (let attempt = 1; attempt <= 6; attempt++) {
        const staged = await ask('notes_listen_stage', { ...ids, reviewId: own.session.reviewId, version: own.session.version ?? version });
        if (staged.value) return openReview(own.session.reviewId);
        if (!/still being prepared/.test(staged.failed.words ?? '') || attempt === 6) {
          status.replaceChildren(failureNotice(staged.failed, 'Not drafted.') ?? '');
          return;
        }
      }
    });

    // Ends the listening here and keeps nothing: the microphone first, then what was sent, discarded at the server.
    async function end(message, again = false) {
      const own = visit;
      if (!own || own.ended) return;
      own.ended = true;
      own.queue = [];
      clearInterval(own.clock);
      if (own.recorder && own.recorder.state !== 'inactive') own.recorder.stop();
      own.stream?.getTracks().forEach((track) => track.stop());
      holdLock(false);
      capture.hidden = true;
      speakersArea.hidden = true;
      say(message, 'warning');
      await ask('notes_listen_discard', { ...ids, sessionId: own.session.sessionId, reviewId: own.session.reviewId });
      if (again) {
        visit = null;
        consent.hidden = false;
        consent.reset();
        startButton.disabled = false;
        consent.querySelector('h3').focus();
      }
    }
  };
}
