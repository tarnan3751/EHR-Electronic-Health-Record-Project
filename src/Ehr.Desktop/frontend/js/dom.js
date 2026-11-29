// The one place the desktop's screens build their elements: the DOM basics, then each component of the brand guide
// (docs/brand/README.md) that the screens share, in the web pages' markup and with the guide's sc- classes. Text goes
// in as text, never HTML. Dates and times are in time.js. Imports nothing.
//
// What to use (each is described where it is defined):
//   elements       byId, el, button, link, show, setText, replaceChanged
//   notices        notice (standing), answerNotice (answers an action: takes the focus), liveNotice (a passive update:
//                  announced, never focused), asAnswer, asLive, focusAnswer, fillNotice, stated, failureNotice,
//                  sensitiveNotice
//   page head      backLink, pageHead, title, screenTitle
//   forms          field, showFields, refuseFields, actions, busy
//   the rest       tag, sheet, empty, muted, loading, table, cell, dash, version, patientBanner, trendFigure

// ---- Elements -------------------------------------------------------------------------------------------------------

export const byId = (id) => document.getElementById(id);

export function el(tag, properties = {}, ...children) {
  const element = document.createElement(tag);
  Object.assign(element, properties);
  element.append(...children);
  return element;
}

// A button is secondary unless it says otherwise (docs/brand: Button): `className` 'sc-btn sc-btn--primary' for the
// page's one primary, 'sc-btn sc-btn--quiet', 'sc-btn sc-btn--compact', 'sc-btn sc-btn--danger'.
export function button(label, onClick, className = 'sc-btn') {
  const element = el('button', { type: 'button', textContent: label, className });
  element.addEventListener('click', onClick);
  return element;
}

// A link that acts on the page, as the app bar's do: what opens a screen is a link, what does something a button
// (docs/brand: "What does something is a button, what opens a view a link"). With 'sc-btn sc-btn--compact' it is
// drawn as a compact button ("Add allergy"); inside sc-actions with no class it is the quiet "Cancel".
export function link(words, onClick, className = '') {
  const element = el('a', { href: '#', textContent: words, className });
  element.addEventListener('click', (event) => {
    event.preventDefault();
    onClick(event);
  });
  return element;
}

// Shows `text` in `element`, or hides it when there is none.
export function show(element, text) {
  element.hidden = !text;
  element.textContent = text ?? '';
}

// Writes `text` into `element` only when it differs, so a live region (role="status") isn't announced again on every
// redraw with the same words. Returns whether it wrote.
export function setText(element, text) {
  if (element.textContent === text) return false;
  element.textContent = text;
  return true;
}

// Replaces `element`'s children only when `key` (the words or values they show) differs from the last time: the same
// rule as setText, for content with elements in it. Returns whether it drew.
const drawnKeys = new WeakMap();

export function replaceChanged(element, key, ...children) {
  if (drawnKeys.get(element) === key) return false;
  drawnKeys.set(element, key);
  element.replaceChildren(...children);
  return true;
}

// ---- Notices (docs/brand: Notice) -----------------------------------------------------------------------------------
//
// A notice starts with its state, its own short sentence ending in a full stop, in sc-notice__state; then at most one
// sentence. Tones: 'success', 'info', 'warning', 'danger'.
//
// How a notice reaches the person, never both ways at once:
//   - It ANSWERS AN ACTION the person just took ("Saved.", "Not saved. Fix the highlighted fields and try again."):
//     answerNotice, or asAnswer on a notice built otherwise. It has no live-region role, it can take the focus
//     (tabindex="-1", data-focus), and the caller focuses it once it is in the document (focusAnswer). A form that
//     comes back with mistakes puts the focus in the first field to fix instead.
//   - It is a PASSIVE UPDATE nobody asked for just now (autosave state, a background sync, a screen that loaded with
//     no server): liveNotice, or asLive. role="status" (role="alert" for warning and danger), never focused.
//   - A notice drawn as part of a screen that has just opened, with the focus going to the screen's heading, is
//     neither: plain notice().

// A notice with no role and no focus: the standing kind ("Read-only.", "Sensitive items shown. Your view is logged."),
// or one drawn with a screen as it opens.
export function notice(state, text = '', tone = 'warning') {
  return el('p', { className: `sc-notice sc-notice--${tone}` },
    el('span', { className: 'sc-notice__state', textContent: state }), text ? ` ${text}` : '');
}

// A notice that answers what the person just did: put it in the page, then focusAnswer().
export const answerNotice = (state, text = '', tone = 'success') => asAnswer(notice(state, text, tone));

// A notice that updates on its own: announced as it appears, never focused.
export const liveNotice = (state, text = '', tone = 'info') => asLive(notice(state, text, tone), tone);

// The notice in `element` (itself, or the sc-notice inside a failure notice's wrapper).
const noticeIn = (element) => (element.matches('.sc-notice') ? element : element.querySelector('.sc-notice') ?? element);

// Makes a notice built elsewhere (failureNotice, stated) the answer to an action: no live-region role, focusable, and
// marked for focusAnswer. Returns `element`; null stays null.
export function asAnswer(element) {
  if (!element) return element;
  const target = noticeIn(element);
  target.removeAttribute('role');
  target.tabIndex = -1;
  target.dataset.focus = '';
  return element;
}

// Makes `element` a passive update: role="alert" for a warning or danger, role="status" for anything else.
export function asLive(element, tone) {
  if (!element) return element;
  noticeIn(element).setAttribute('role', tone === 'danger' || tone === 'warning' ? 'alert' : 'status');
  return element;
}

// Focuses the answer in `scope` (an element marked by answerNotice or asAnswer: `scope` itself or the first inside it),
// once it is in the document. Returns whether it did.
export function focusAnswer(scope) {
  if (!scope) return false;
  const target = scope.matches?.('[data-focus]') ? scope : scope.querySelector?.('[data-focus]');
  if (!target?.isConnected) return false;
  target.focus();
  return true;
}

// The standing notice over a list with sensitive items: shown, "Sensitive items shown. Your view is logged." and "Hide
// sensitive items"; else, with `hidden` of them left out, "Sensitive items hidden.", `hiddenWords(hidden)` and "Show
// sensitive items"; else none. `what` names them ('items', 'addenda', 'summaries'). The link (data-toggle="sensitive")
// calls `toggle(showing)`; `mark` puts data-sensitive="shown" or "hidden" on the notice. Returns [] or [notice].
export function sensitiveNotice({ shown, hidden, hiddenWords, toggle, what = 'items', mark = false }) {
  const say = (state, words, showing) => {
    const said = notice(`Sensitive ${what} ${state}.`, `${words} `, 'info');
    if (mark) said.dataset.sensitive = state;
    const control = link(`${showing ? 'Show' : 'Hide'} sensitive ${what}`, () => toggle(showing));
    control.dataset.toggle = 'sensitive';
    said.append(control);
    return [said];
  };
  if (shown) return say('shown', 'Your view is logged.', false);
  if (hidden > 0) return say('hidden', hiddenWords(hidden), true);
  return [];
}

// [state, sentence] for words that may start with a state of their own: "Not saved. The order changed." keeps "Not
// saved." (a first sentence of at most three words); other words take `state`.
function ownState(state, words) {
  const own = /^([^.]{1,30}\.)\s+(.+)$/s.exec(words ?? '');
  return own && own[1].split(' ').length <= 3 ? [own[1], own[2]] : [state, words ?? ''];
}

// A notice for words from the Rust side or the server, which may start with their own state; passive (asLive), as the
// failures have always been. Wrap it in asAnswer() when it answers the person's action.
export function stated(state, words, tone) {
  const [shownState, sentence] = ownState(state, words);
  return asLive(notice(shownState, sentence, tone), tone);
}

// Fills a notice that is part of the page (index.html's #sign-in-problem, #sync-problem, …) with `words`, under
// `state` unless they start with their own, or hides it when there are none. With no `state`, the words are the state
// ("Offline charts updated Nov 29, 2026 01:06 CST."). Its role, if any, is the page's. Drawn only when something
// changed, so a live region isn't announced again.
export function fillNotice(place, state, words, tone) {
  if (!words) {
    place.hidden = true;
    replaceChanged(place, '');
    return;
  }
  let [shownState, sentence] = ownState(state, words);
  if (!shownState) [shownState, sentence] = [sentence, ''];
  place.className = `sc-notice sc-notice--${tone}`;
  place.hidden = false;
  replaceChanged(place, JSON.stringify([shownState, sentence, tone]),
    el('span', { className: 'sc-notice__state', textContent: shownState }), sentence ? ` ${sentence}` : '');
}

// The notice for a request that didn't happen, from the kind the Rust side gives it, or none when there's nothing to
// draw. Passive (announced); wrap it in asAnswer() when it answers the person's action. `state` is the word a refusal
// or a problem starts with: "Not saved." for a write, "Not shown." for a read.
//   unreachable  no server answered: "<state> Offline.", with "Try again" under it when `retry` is given
//   unknown      a write sent and not confirmed: "Not confirmed." and the Rust side's words (what to check before
//                trying again); never sent again, and the caller reloads, so the person sees whether it was applied
//   refused      the server's words, which may start with their own state; a form's field messages go beside their
//                fields (showFields)
//   stopped      locked, signed out or the sign-in over: nothing is drawn, and the lock or the sign-in takes over
//   problem      anything else, as a refusal
export function failureNotice(failed, state, retry) {
  switch (failed.kind) {
    case 'stopped':
      return null;
    case 'unreachable': {
      const offline = asLive(notice(state, 'Offline.', 'warning'), 'warning');
      if (!retry) return offline;
      const again = button('Try again', () => busy(again, retry));
      return el('div', { className: 'desktop-notice' }, offline, actions(again));
    }
    case 'unknown':
      return asLive(notice('Not confirmed.', failed.words ?? '', 'warning'), 'warning');
    default:
      return stated(state, failed.words, 'danger');
  }
}

// ---- Page head and title (docs/brand: sc-back, sc-pagehead, sc-title) ----------------------------------------------

// The way back, "Back to chart": a link that calls `go`.
export const backLink = (words, go) => link(words, go, 'sc-back');

// The line above a title: each way back (a backLink, or an array of them: two ways back sit together on the left), in
// its own <p>, then the page's own actions on the right as compact buttons.
export function pageHead(backs, ...pageActions) {
  const ways = [backs].flat().filter(Boolean).map((back) => el('p', {}, back));
  return el('div', { className: 'sc-pagehead' }, ...ways, ...(pageActions.length ? [actions(...pageActions)] : []));
}

// A view's or a screen's title, which takes the focus when it opens: level 1 for a view, 2 for a screen drawn over the
// chart (under the banner's h1; screenTitle). Tags (tag()) sit on its line, inside sc-title.
export function title(level, words, ...tags) {
  const heading = el(`h${level}`, { tabIndex: -1, textContent: words });
  if (tags.length) {
    heading.className = 'sc-title';
    heading.append(...tags.flatMap((each) => [' ', each]));
  }
  return heading;
}

export const screenTitle = (words, ...tags) => title(2, words, ...tags);

// ---- Forms (docs/brand: TextField, sc-actions) ----------------------------------------------------------------------

let fieldCount = 0;

// A field: its label, " (required)" when it is, the control, an optional hint, and the place for its error, both tied
// to the control by aria-describedby. The error's data-for is the field's name, for showFields, which also sets
// aria-invalid. Each field gets an id of its own unless `id` is given.
export function field(label, name, control, { required = false, hint = '', id } = {}) {
  const controlId = id ?? `field-${++fieldCount}`;
  control.id = controlId;
  control.name = name;
  control.classList.add('sc-field__input');
  if (required) control.required = true;
  const labelElement = el('label', { className: 'sc-field__label', htmlFor: controlId, textContent: label });
  if (required) labelElement.append(' ', el('span', { textContent: '(required)' }));
  const parts = [labelElement, control];
  const describedBy = [];
  if (hint) {
    parts.push(el('p', { className: 'sc-field__hint', id: `${controlId}-hint`, textContent: hint }));
    describedBy.push(`${controlId}-hint`);
  }
  const error = el('p', { className: 'sc-field__error', id: `${controlId}-error` });
  error.dataset.for = name;
  parts.push(error);
  describedBy.push(`${controlId}-error`);
  control.setAttribute('aria-describedby', describedBy.join(' '));
  return el('div', { className: 'sc-field' }, ...parts);
}

// A form's field messages beside their fields (each field's error has data-for, its name), aria-invalid on each
// control with one, and the words of any field with no place on the form, for the notice above it.
export function showFields(form, fields = {}) {
  const placed = new Set();
  for (const place of form.querySelectorAll('[data-for]')) {
    const name = place.dataset.for;
    const messages = fields[name] ?? [];
    place.textContent = messages.join(' ');
    if (messages.length) placed.add(name);
    const control = form.elements.namedItem(name);
    if (control instanceof Element) {
      if (messages.length) control.setAttribute('aria-invalid', 'true');
      else control.removeAttribute('aria-invalid');
    }
  }
  return Object.entries(fields).filter(([name]) => !placed.has(name)).flatMap(([, messages]) => messages).join(' ');
}

// A form refused field by field: each message beside its field (showFields), one notice in `place`, "Not saved." (or
// `state`) and the words of any field with no place on the form, else `fix`, and the cursor in the first field to fix,
// else in `first`. `say` builds the notice as the form's other answers are said: answerNotice, notice or stated. With
// `orAnswer`, a notice with no field to focus is the answer and takes the focus. Returns false, changing nothing, when
// `fields` names none.
export function refuseFields(form, place, fields, { state = 'Not saved.', fix = 'Fix the highlighted fields and try again.', say = answerNotice, first = null, orAnswer = false } = {}) {
  if (!fields || !Object.keys(fields).length) return false;
  const rest = showFields(form, fields);
  const target = form.querySelector('[aria-invalid="true"]') ?? first;
  const shown = say(state, rest || fix, 'danger');
  place.replaceChildren(!target && orAnswer ? asAnswer(shown) : shown);
  if (target) target.focus();
  else if (orAnswer) focusAnswer(shown);
  return true;
}

// A row of actions: the primary first, then the secondary, then "Cancel" as a quiet link (link('Cancel', …)).
export function actions(...items) {
  return el('div', { className: 'sc-actions' }, ...items);
}

// Disables `control` while `work` runs, so nothing is sent twice from it.
export async function busy(control, work) {
  control.disabled = true;
  try {
    return await work();
  } finally {
    control.disabled = false;
  }
}

// ---- Tags, empty states, tables -------------------------------------------------------------------------------------

// A tag (docs/brand: Tag): neutral, or in a tone ('success', 'warning', 'danger', 'info').
export const tag = (text, tone) => el('span', { className: tone ? `sc-tag sc-tag--${tone}` : 'sc-tag', textContent: text });

// A part of a screen (docs/brand: Sheet): its title (h3) over a hairline, then what is in it.
export const sheet = (words, ...content) => el('section', { className: 'sc-sheet' }, el('h3', { textContent: words }), ...content);

// A list or table with nothing in it: one quiet framed line ("No results."). Inside a chart panel, use muted() instead.
export const empty = (text) => el('p', { className: 'sc-empty', textContent: text });

// A muted line: an empty list inside a chart panel ("None recorded."), or what isn't shown.
export const muted = (text) => el('p', { className: 'sc-muted', textContent: text });

// While a screen waits for the server: a passive status.
export const loading = () => asLive(el('p', { className: 'sc-status', textContent: 'Loading…' }), 'info');

// A table in its wrap (docs/brand: Table), which scrolls sideways when the table is wider. `headings` is a list of
// [words, className]: 'sc-table__fit' for a column only as wide as its values, 'sc-table__actions' for the row's
// actions; empty words are read "Actions". Each heading has scope="col".
export function table(wrapClass, headings, rows) {
  const head = el('tr', {}, ...headings.map(([text, className = '']) => {
    const th = el('th', { scope: 'col', className });
    if (text) th.textContent = text;
    else th.append(el('span', { className: 'sc-visually-hidden', textContent: 'Actions' }));
    return th;
  }));
  return el('div', { className: `sc-table-wrap ${wrapClass}`.trim() },
    el('table', { className: 'sc-table' }, el('thead', {}, head), el('tbody', {}, ...rows)));
}

// Table cells: plain, in a class ('sc-table__mono' for dates, times and readings), or the muted dash of an empty one.
export const cell = (className, ...content) => el('td', { className }, ...content);
export const dash = () => el('td', { className: 'sc-table__muted', textContent: '—' });

// One version of a phrase or a draft, under its label ("Theirs (saved)", "Mine (not saved)"), for a dl.sc-versions.
export function version(label, ...content) {
  return el('div', { className: 'sc-version' }, el('dt', { className: 'sc-version__label', textContent: label }), el('dd', {}, ...content));
}

// ---- Patient banner (docs/brand: PatientBanner; the web's _PatientBanner.cshtml) -----------------------------------
//
// `patient`: { name ("Family, Given"), mrn, born (written, "Mar 4, 1970"), gender }. `level`: the name's heading level
// (1 under the app bar, 2 inside a view whose title is the h1), or 0 for a plain line. `allergies`: null where the
// screen doesn't read them (no allergy area), else { items: [{ display, reaction, high }], status } with status
// 'none-known' for "No known allergies" and anything else, with no items, for "No allergy information recorded".
// `until`: the written end of break-the-glass access, for its danger tag.
export function patientBanner(patient, { level = 1, allergies = null, until = null } = {}) {
  const name = el(level ? `h${level}` : 'p', { className: 'sc-banner__name', textContent: patient.name });
  const meta = el('div', { className: 'sc-banner__meta' },
    el('span', {}, 'MRN ', el('span', { className: 'sc-banner__mrn', textContent: patient.mrn })),
    ...(patient.born ? [el('span', { textContent: `Born ${patient.born}` })] : []),
    ...(patient.gender ? [el('span', { className: 'sc-banner__gender', textContent: patient.gender })] : []));
  const end = [];
  if (until) end.push(tag(`Break-the-glass access until ${until}`, 'danger'));
  if (allergies) {
    if (allergies.items.length) {
      const list = el('ul', {}, ...allergies.items.map((allergy) => el('li', { className: allergy.high ? 'sc-allergy sc-allergy--high' : 'sc-allergy' },
        ...(allergy.high ? ['High risk: '] : []), el('strong', { textContent: allergy.display }),
        ...(allergy.reaction ? [`: ${allergy.reaction}`] : []))));
      list.setAttribute('aria-label', 'Allergies');
      end.push(list);
    } else if (allergies.status === 'none-known') {
      end.push(el('span', { className: 'sc-allergy', textContent: 'No known allergies' }));
    } else {
      end.push(el('span', { className: 'sc-allergy sc-allergy--none', textContent: 'No allergy information recorded' }));
    }
  }
  const banner = el('section', { className: 'sc-banner' }, name, meta, ...(end.length ? [el('div', { className: 'sc-banner__end' }, ...end)] : []));
  banner.setAttribute('aria-label', 'Patient');
  return banner;
}

// ---- Trend chart (docs/brand: sc-trend; the web's _Trend.cshtml) ----------------------------------------------------
//
// One measure over time: its title, the chart in the server's coordinates (the reference range as a band behind the
// line, each value a circle, or a diamond when outside the range, so shape says it as well as color), the sentence
// that says what it shows, and every value in a table, so the chart is never the only way to read them.
//   code       the measure's code (data-trend)
//   title      what is measured ("Systolic blood pressure"), and `unit` after it in the caption when given
//   chart      { width, height, band: { y, height } | null, line, points: [{ x, y, outside }] }, or null for none
//   summary    the sentence under the chart; `note` (optional) more words for a screen reader only
//   clockName  the clock the table's times are on ("clinic time")
//   rows       [[taken, value]], written as they are shown
const SVG = 'http://www.w3.org/2000/svg';

function svg(name, attributes) {
  const element = document.createElementNS(SVG, name);
  for (const [key, value] of Object.entries(attributes)) element.setAttribute(key, String(value));
  return element;
}

function trendChart(title, { width, height, band, line, points }) {
  const drawing = svg('svg', {
    class: 'sc-trend__chart', viewBox: `0 0 ${width} ${height}`, role: 'img', focusable: 'false',
    'aria-label': `Chart of ${title.toLowerCase()}, described under it`,
  });
  if (band) drawing.append(svg('rect', { class: 'sc-trend__range', x: 0, y: band.y, width, height: band.height }));
  drawing.append(svg('polyline', { class: 'sc-trend__line', points: line }));
  for (const point of points) {
    const [x, y] = [Number(point.x), Number(point.y)];
    drawing.append(point.outside
      ? svg('rect', { class: 'sc-trend__point sc-trend__point--outside', x: x - 4, y: y - 4, width: 8, height: 8, transform: `rotate(45 ${point.x} ${point.y})` })
      : svg('circle', { class: 'sc-trend__point', cx: point.x, cy: point.y, r: 3.5 }));
  }
  return drawing;
}

export function trendFigure({ code, title: measure, unit, chart, summary, note, clockName, rows }) {
  const sentence = el('p', { className: 'sc-trend__summary' }, summary ?? '');
  if (note) sentence.append(el('span', { className: 'sc-visually-hidden', textContent: ` ${note}` }));
  const values = el('table', { className: 'sc-table' },
    el('thead', {}, el('tr', {}, el('th', { scope: 'col', textContent: `Taken (${clockName})` }), el('th', { scope: 'col', textContent: 'Value' }))),
    el('tbody', {}, ...rows.map(([taken, value]) => el('tr', {}, cell('sc-table__mono', taken), cell('sc-table__mono', value)))));
  const figure = el('figure', { className: 'sc-trend' },
    el('figcaption', { className: 'sc-trend__title', textContent: unit ? `${measure} (${unit})` : measure }),
    ...(chart ? [trendChart(measure, chart)] : []), sentence,
    el('details', { className: 'sc-trend__values' }, el('summary', { textContent: 'The values as a table' }),
      el('div', { className: 'sc-table-wrap' }, values)));
  if (code != null) figure.dataset.trend = code;
  return figure;
}
