// The chart's Messages action, as the web's message pages (Areas/Clinical/Pages/Patients/Messages): the latest
// conversations, one conversation with a reply, and a new conversation. Asked of the server (inbox.rs) whenever shown:
// nothing of a conversation, nor a message being written, is kept on this computer. The server decides who may read
// and write.
//
// A send is sent once: one the server didn't confirm says where to check before sending again. What was typed stays in
// the form whenever a send fails.
//
// The screens share one place; each draw or request moves `moves` on, and a late answer is dropped.

import { answerNotice, asAnswer, backLink, busy, el, empty, failureNotice, field, focusAnswer, link, loading, muted, pageHead, refuseFields, screenTitle, showFields, tag } from '../dom.js';
import { clinicTime } from '../time.js';
import { countInbox } from './count.js';
import { ask } from '../tauri.js';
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

// Once a screen is drawn: the focus on the answer to what the person just did, if it shows one, or on its heading.
function focusScreen(screen) {
  if (!focusAnswer(screen.element)) screen.element.querySelector('h2')?.focus();
}

// A required field as the web's forms draw it: "Subject (required)" (dom.js field).
let fields = 0;
const required = (control, label, name) => field(label, name, control, { required: true, id: `message-field-${++fields}` });

// While a screen waits for the server: its head and heading, and Loading….
function waiting({ screen }, words, head) {
  screen.element.replaceChildren(head, screenTitle(words), loading());
}

// A send the server didn't confirm: the state, and where to check before sending again, said here rather than in the
// Rust side's general words, since this screen knows the place.
const unconfirmed = (check) => answerNotice('Not confirmed.', check, 'warning');

// The latest conversations, each "New" when the patient has written since the care team last opened it. `shown` is a
// notice to keep under the title.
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
        ...(thread.new ? [' ', tag('New', 'info')] : []),
        ' ', el('span', { className: 'sc-muted', textContent: `· ${clinicTime(thread.lastMessageAt, list.clinicTimeZone, false)}` })))))
      : empty('No messages.'));
  }
  screen.element.replaceChildren(head, screenTitle('Messages'), ...parts);
  focusScreen(screen);
}

// The ways back from a conversation: the chart, then the inbox or the conversations.
function threadHead(context) {
  const { screen } = context;
  const chart = backLink('Back to chart', () => screen.close());
  return pageHead([chart, context.inbox ? backLink('Back to inbox', context.inbox) : backLink('Back to messages', () => drawList(context))]);
}

// One conversation: its messages, the care team's as the reader's own, then the reply or why there is none. `shown`:
// a notice to keep above the messages; `typed`: the reply to keep in the form.
async function drawThread(context, thread, shown = null, typed = '') {
  const { patient, screen } = context;
  const mine = move(context);
  waiting(context, 'Conversation', threadHead(context));
  const { value: conversation, failed } = await ask('messages_thread', { patient: patient.id, thread });
  if (!current(context, mine)) return;
  if (failed) {
    const said = failureNotice(failed, 'Not shown.', () => drawThread(context, thread, shown, typed));
    if (!said) return;
    screen.element.replaceChildren(threadHead(context), screenTitle('Conversation'), ...(shown ? [shown] : []), said);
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
  const parts = [threadHead(context), screenTitle(conversation.subject), ...(shown ? [shown] : []), messages];
  parts.push(conversation.mayReply ? replyForm(context, thread, mine, typed) : muted(conversation.cannotReply));
  screen.element.replaceChildren(...parts);
  focusScreen(screen);
}

// Why a send failed: field messages beside their fields (dom.js refuseFields), else the failure's notice, focused.
// Nothing typed is cleared.
function showProblem(form, problem, failed, fixWords) {
  if (refuseFields(form, problem, failed.kind === 'refused' ? failed.fields : null, { state: 'Not sent.', fix: fixWords })) return;
  showFields(form, {});
  const said = asAnswer(failureNotice(failed, 'Not sent.'));
  problem.replaceChildren(...(said ? [said] : []));
  focusAnswer(problem);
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
        // A reply answers the patient's message in the inbox.
        countInbox();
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
  screen.element.replaceChildren(screen.backLink(), screenTitle('New message'), form);
  focusScreen(screen);
}
