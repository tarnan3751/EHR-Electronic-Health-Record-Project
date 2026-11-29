// A patient's conversations, for a clinician: the chart's "Messages" action (patients/actions.js), as the web's
// message pages show them (Areas/Clinical/Pages/Patients/Messages, and the chart's Messages section): the latest
// conversations, one conversation with its messages and a reply, and a new conversation. Each screen draws in the
// action's place, under the patient's banner, and asks the server through the Rust side (src-tauri/src/inbox.rs)
// whenever it's shown: nothing of a conversation, nor a message being written, is kept on this computer, so there is
// no offline version. The server is the judge of who may read and write: a chart not open to the clinician is refused
// in its words; open only under emergency access, the conversation reads and says how to reply.
//
// A send is never repeated: one the server didn't confirm says so, and where to check before sending again. What was
// typed stays in the form whenever a send fails. What a send came to is one notice, which takes the focus (dom.js
// answerNotice): "Sent." over the conversation, or why not in the form, where a refusal with field messages puts the
// cursor in the first field to fix instead.
//
// One place (the action's `screen`) shows the list, a conversation and the new-message form in turn: each time it is
// drawn, or a request for it set off, the place's `moves` goes on, and an answer that arrives once the person has gone
// elsewhere in it is dropped, never drawn over what they chose since.

import { answerNotice, asAnswer, backLink, busy, el, empty, failureNotice, field, focusAnswer, link, loading, muted, pageHead, showFields, title } from '../dom.js';
import { clinicTime } from '../time.js';
import { ask } from '../admin/common.js';
import { registerChartAction } from '../patients/actions.js';

// The pages' limits (SecureMessages.MaximumSubject and MaximumBody).
const MAXIMUM_SUBJECT = 150;
const MAXIMUM_BODY = 4000;

registerChartAction({
  id: 'messages',
  label: 'Messages',
  // `params`, from the inbox (inbox/view.js): { thread, inbox } to open that conversation at once, with `inbox` the way
  // back to it, beside the chart's.
  open(patient, screen, params) {
    const context = { patient, screen, inbox: params?.inbox ?? null, moves: 0 };
    if (params?.thread) drawThread(context, params.thread);
    else drawList(context);
  },
});

// A new move in the place: what was shown, or on its way, before it is no longer current.
const move = (context) => ++context.moves;
const current = (context, mine) => context.screen.isOpen() && context.moves === mine;

// The heading each screen starts with, which takes the focus once the screen is drawn.
const heading = (text) => title(2, text);

// Once a screen is drawn: the focus on the answer to what the person just did, if it shows one, or on its heading.
function focusScreen(screen) {
  if (!focusAnswer(screen.element)) screen.element.querySelector('h2')?.focus();
}

// A required field as the web's forms draw it: "Subject (required)" (dom.js field).
let fields = 0;
const required = (control, label, name) => field(label, name, control, { required: true, id: `message-field-${++fields}` });

// While a screen waits for the server: its head and heading, and Loading….
function waiting({ screen }, words, head) {
  screen.element.replaceChildren(head, heading(words), loading());
}

// A send the server didn't confirm: the state, and where to check before sending again, said here rather than in the
// Rust side's general words, since this screen knows the place.
const unconfirmed = (check) => answerNotice('Not confirmed.', check, 'warning');

// The chart's Messages section, on a screen of its own: "New message" on the line above the title for a clinician who
// may write, then the latest conversations, latest first, each "New" when the patient has written since the care team
// last opened it. `shown` is a notice to keep under the title.
async function drawList(context, shown = null) {
  const { patient, screen } = context;
  const mine = move(context);
  waiting(context, 'Messages', screen.backLink());
  const { value: list, failed } = await ask('messages_list', { patient: patient.id });
  if (!current(context, mine)) return;
  const parts = [];
  if (shown) parts.push(shown);
  let head = screen.backLink();
  if (failed) {
    const said = failureNotice(failed, 'Not shown.', () => drawList(context));
    if (!said) return;
    parts.push(said);
  } else {
    // What opens a screen is a link, drawn as a compact button (docs/brand).
    if (list.mayWrite) head = pageHead(backLink('Back to chart', () => screen.close()), link('New message', () => drawNew(context), 'sc-btn sc-btn--compact'));
    parts.push(list.threads.length
      ? el('div', { className: 'sc-panel' }, el('ul', { className: 'sc-list' }, ...list.threads.map((thread) => el('li', {},
        link(thread.subject, () => drawThread(context, thread.id)),
        ...(thread.new ? [' ', el('span', { className: 'sc-tag sc-tag--info', textContent: 'New' })] : []),
        ' ', el('span', { className: 'sc-muted', textContent: `· ${clinicTime(thread.lastMessageAt, list.clinicTimeZone, false)}` })))))
      : empty('No messages.'));
  }
  screen.element.replaceChildren(head, heading('Messages'), ...parts);
  focusScreen(screen);
}

// The ways back from a conversation, chart first, together on the left (docs/brand: sc-back): the chart and the inbox
// when it came from there, as the web's conversation page offers them; the chart and the conversations otherwise.
function threadHead(context) {
  const { screen } = context;
  const chart = backLink('Back to chart', () => screen.close());
  return pageHead([chart, context.inbox ? backLink('Back to inbox', context.inbox) : backLink('Back to messages', () => drawList(context))]);
}

// One conversation: its messages in order (docs/brand: messages), the care team's marked as the reader's own, then the
// reply, or why there is none. `shown` is a notice to keep above the messages: "Sent.", or a send not confirmed; `typed`
// the reply to keep in the form.
async function drawThread(context, thread, shown = null, typed = '') {
  const { patient, screen } = context;
  const mine = move(context);
  waiting(context, 'Conversation', threadHead(context));
  const { value: conversation, failed } = await ask('messages_thread', { patient: patient.id, thread });
  if (!current(context, mine)) return;
  if (failed) {
    const said = failureNotice(failed, 'Not shown.', () => drawThread(context, thread, shown, typed));
    if (!said) return;
    screen.element.replaceChildren(threadHead(context), heading('Conversation'), ...(shown ? [shown] : []), said);
    focusScreen(screen);
    return;
  }
  const messages = el('ol', { className: 'sc-thread' }, ...conversation.messages.map((message) => {
    const item = el('li', { className: `sc-message${message.mine ? ' sc-message--mine' : ''}` },
      el('p', { className: 'sc-message__head' }, el('strong', { textContent: message.from }), ' · ',
        el('span', { className: 'sc-message__time', textContent: clinicTime(message.sentAt, conversation.clinicTimeZone) })),
      el('p', { className: 'sc-message__body', textContent: message.body }));
    item.dataset.message = message.sender;
    return item;
  }));
  messages.setAttribute('aria-label', 'Messages');
  const parts = [threadHead(context), heading(conversation.subject), ...(shown ? [shown] : []), messages];
  parts.push(conversation.mayReply ? replyForm(context, thread, mine, typed) : muted(conversation.cannotReply));
  screen.element.replaceChildren(...parts);
  focusScreen(screen);
}

// The form's own errors, one notice: with field messages, "Not sent." and `fixWords` (or the words of a field with no
// place on the form), each message beside its field and the cursor in the first; otherwise the failure's notice, which
// takes the focus. Nothing typed is cleared.
function showProblem(form, problem, failed, fixWords) {
  const fields = failed.kind === 'refused' ? failed.fields ?? {} : {};
  const others = showFields(form, fields);
  if (Object.keys(fields).length) {
    problem.replaceChildren(answerNotice('Not sent.', others || fixWords, 'danger'));
    form.querySelector('[aria-invalid="true"]')?.focus();
  } else {
    const said = asAnswer(failureNotice(failed, 'Not sent.'));
    problem.replaceChildren(...(said ? [said] : []));
    focusAnswer(problem);
  }
}

function replyForm(context, thread, shownAt, typed) {
  const { patient } = context;
  const body = el('textarea', { rows: 6, maxLength: MAXIMUM_BODY, value: typed });
  const problem = el('div');
  const send = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'Send reply' });
  const form = el('form', { className: 'sc-form sc-formcard sc-formcard--wide', noValidate: true }, problem, required(body, 'Reply', 'body'), send);
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    busy(send, async () => {
      const { failed } = await ask('messages_reply', { patient: patient.id, thread, body: body.value });
      // Sent or not, an answer for a conversation no longer shown changes nothing on the screen.
      if (!current(context, shownAt)) return;
      if (!failed) {
        drawThread(context, thread, answerNotice('Sent.'));
      } else if (failed.kind === 'unknown') {
        // Asked again, with what was typed kept, so the person sees whether it went; never sent again from here.
        drawThread(context, thread, unconfirmed('Check the conversation before sending again.'), body.value);
      } else if (failed.kind !== 'stopped') {
        showProblem(form, problem, failed, 'Fix the highlighted field and try again.');
      }
    });
  });
  return form;
}

// A new conversation, as the New message page asks for it: a subject and the message.
function drawNew(context) {
  const { patient, screen } = context;
  const mine = move(context);
  const subject = el('input', { maxLength: MAXIMUM_SUBJECT, autocomplete: 'off' });
  const body = el('textarea', { rows: 8, maxLength: MAXIMUM_BODY });
  const problem = el('div');
  const send = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'Send message' });
  const cancel = link('Cancel', () => drawList(context));
  const form = el('form', { className: 'sc-form sc-formcard sc-formcard--wide', noValidate: true }, problem,
    required(subject, 'Subject', 'subject'), required(body, 'Message', 'body'), el('div', { className: 'sc-actions' }, send, cancel));
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    busy(send, async () => {
      const { value: sent, failed } = await ask('messages_start', { patient: patient.id, subject: subject.value, body: body.value });
      if (!current(context, mine)) return;
      if (!failed) {
        drawThread(context, sent.threadId, answerNotice('Sent.'));
      } else if (failed.kind === 'unknown') {
        // The form stays as typed; the list (Cancel) shows whether it went. Never sent again from here.
        problem.replaceChildren(unconfirmed('Check Messages before sending again.'));
        focusAnswer(problem);
      } else if (failed.kind !== 'stopped') {
        showProblem(form, problem, failed, 'Fix the highlighted fields and try again.');
      }
    });
  });
  screen.element.replaceChildren(screen.backLink(), heading('New message'), form);
  focusScreen(screen);
}
