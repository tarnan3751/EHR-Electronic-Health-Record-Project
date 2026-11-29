// A patient's conversations, for a clinician: the chart's "Messages" action (patients/actions.js), as the web's
// message pages show them (Areas/Clinical/Pages/Patients/Messages, and the chart's Messages section): the latest
// conversations, one conversation with its messages and a reply, and a new conversation. Each screen draws in the
// action's place, under the patient's banner, and asks the server through the Rust side (src-tauri/src/inbox.rs)
// whenever it's shown: nothing of a conversation, nor a message being written, is kept on this computer, so there is
// no offline version. The server is the judge of who may read and write: a chart not open to the clinician is refused
// in its words; open only under emergency access, the conversation reads and says how to reply.
//
// A send is never repeated: one the server didn't confirm says it may have been sent and to check the conversation
// first (common.js, `unknown`). What was typed stays in the form whenever a send fails.
//
// One place (the action's `screen`) shows the list, a conversation and the new-message form in turn: each time it is
// drawn, or a request for it set off, the place's `moves` goes on, and an answer that arrives once the person has gone
// elsewhere in it is dropped, never drawn over what they chose since.

import { button, el, field, notice } from '../dom.js';
import { announced, ask, busy, failureNotice, link, loading, showFields } from '../admin/common.js';
import { registerChartAction } from '../patients/actions.js';
import { clinicTime } from '../patients/parts.js';

// The pages' limits (SecureMessages.MaximumSubject and MaximumBody).
const MAXIMUM_SUBJECT = 150;
const MAXIMUM_BODY = 4000;

// The inbox's way back, given by the Inbox view (inbox/view.js) so that this module doesn't import it.
let backToInbox = null;

export function setBackToInbox(given) {
  backToInbox = given;
}

registerChartAction({
  id: 'messages',
  label: 'Messages',
  // `params`, from the inbox: { thread, fromInbox } to open that conversation at once.
  open(patient, screen, params) {
    const context = { patient, screen, fromInbox: Boolean(params?.fromInbox), moves: 0 };
    if (params?.thread) drawThread(context, params.thread);
    else drawList(context);
  },
});

// A new move in the place: what was shown, or on its way, before it is no longer current.
const move = (context) => ++context.moves;
const current = (context, mine) => context.screen.isOpen() && context.moves === mine;

// The heading each screen starts with, which takes the focus once the screen is drawn.
const heading = (text) => el('h2', { tabIndex: -1, textContent: text });

function focusHeading(screen) {
  screen.element.querySelector('h2')?.focus();
}

// A label as the web's forms write it: "Subject (required)".
function required(control, label, name) {
  const wrapper = field(label, name, control);
  control.required = true;
  control.className = 'sc-field__input';
  wrapper.querySelector('label').append(' ', el('span', { textContent: '(required)' }));
  return wrapper;
}

// While a screen waits for the server: its head and heading, and Loading….
function waiting({ screen }, title, head) {
  screen.element.replaceChildren(head, heading(title), loading());
}

// A send the server didn't confirm: its words as a warning, and what to do before sending again.
function unconfirmed(failed, check) {
  const said = failureNotice(failed, 'Not sent.');
  said?.append(` It may have been sent: ${check} before sending again.`);
  return said;
}

// The chart's Messages section, on a screen of its own: "New message" for a clinician who may write, then the latest
// conversations, latest first, each "New" when the patient has written since the care team last opened it.
async function drawList(context, shown = null) {
  const { patient, screen } = context;
  const mine = move(context);
  waiting(context, 'Messages', screen.backLink());
  const { value: list, failed } = await ask('messages_list', { patient: patient.id });
  if (!current(context, mine)) return;
  const parts = [screen.backLink(), heading('Messages')];
  if (shown) parts.push(shown);
  if (failed) {
    const said = failureNotice(failed, 'Not shown.', () => drawList(context));
    if (!said) return;
    parts.push(said);
  } else {
    if (list.mayWrite) {
      parts.push(el('p', { className: 'sc-actions' }, button('New message', () => drawNew(context), 'sc-btn sc-btn--compact')));
    }
    parts.push(list.threads.length
      ? el('ul', { className: 'sc-list' }, ...list.threads.map((thread) => el('li', {},
        link(thread.subject, () => drawThread(context, thread.id)),
        ...(thread.new ? [' ', el('span', { className: 'sc-tag sc-tag--info', textContent: 'New' })] : []),
        ' ', el('span', { className: 'sc-muted', textContent: `· ${clinicTime(thread.lastMessageAt, list.clinicTimeZone, false)}` }))))
      : el('p', { className: 'sc-muted', textContent: 'No messages.' }));
  }
  screen.element.replaceChildren(...parts);
  focusHeading(screen);
}

// The way back from a conversation: to the inbox when it came from there, to the chart, and to the list of
// conversations, as the web's conversation page offers the chart and the inbox. One row on the left, the way furthest
// back first.
function threadHead(context) {
  const { screen } = context;
  const ways = [link('Back to chart', () => screen.close(), 'sc-back'), link('Back to messages', () => drawList(context), 'sc-back')];
  if (context.fromInbox && backToInbox) ways.unshift(link('Back to inbox', () => backToInbox(), 'sc-back'));
  return el('div', { className: 'sc-pagehead' }, el('ul', { className: 'sc-actions' }, ...ways.map((way) => el('li', {}, way))));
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
    focusHeading(screen);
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
  parts.push(conversation.mayReply ? replyForm(context, thread, mine, typed) : el('p', { className: 'sc-muted', textContent: conversation.cannotReply }));
  screen.element.replaceChildren(...parts);
  focusHeading(screen);
}

// The form's own errors: the page's notice and each field's message beside it, or the failure's notice. Nothing typed
// is cleared.
function showProblem(form, problem, failed, fixWords) {
  const others = showFields(form, failed.fields);
  if (failed.kind === 'refused' && Object.keys(failed.fields ?? {}).length) {
    problem.replaceChildren(announced(notice('Not sent.', fixWords, 'danger'), 'danger'));
    if (others) problem.append(el('p', { className: 'sc-field__error', textContent: others }));
    form.querySelector('[aria-invalid="true"]')?.focus();
  } else {
    const said = failureNotice(failed, 'Not sent.');
    problem.replaceChildren(...(said ? [said] : []));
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
        drawThread(context, thread, announced(notice('Sent.', '', 'success'), 'success'));
      } else if (failed.kind === 'unknown') {
        // Asked again, with what was typed kept, so the person sees whether it went; never sent again from here.
        drawThread(context, thread, unconfirmed(failed, 'check the conversation'), body.value);
      } else {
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
        drawThread(context, sent.threadId, announced(notice('Sent.', '', 'success'), 'success'));
      } else if (failed.kind === 'unknown') {
        // The form stays as typed; the list (Cancel) shows whether it went. Never sent again from here.
        const said = unconfirmed(failed, 'check Messages');
        problem.replaceChildren(...(said ? [said] : []));
      } else {
        showProblem(form, problem, failed, 'Fix the highlighted fields and try again.');
      }
    });
  });
  screen.element.replaceChildren(screen.backLink(), heading('New message'), form);
  focusHeading(screen);
}
