// "Pre-visit forms", a chart action: the patient's pre-visit forms as the web's forms page shows them
// (Areas/Clinical/Pages/Patients/Forms/Index.cshtml), asking for another before an upcoming appointment, and one form's
// answers (Forms/Response.cshtml). Every form is a sensitive item: the screen shows only how many there are until the
// clinician asks, and the server records the asking. Asked of the server each time it's shown; nothing is kept.

import { announced, ask, busy, failureNotice, loading, showFields } from '../admin/common.js';
import { button, el, field, notice } from '../dom.js';
import { clinicTime } from '../patients/parts.js';
import { draw, head, muted, select, sheet, tag } from './common.js';

const WHY_NOT = {
  'not-on-panel': 'To ask for a pre-visit form, add this patient to My patients.',
  'needs-server': "Asking for a pre-visit form needs the clinic's server.",
  'no-appointments': 'No upcoming appointments.',
};

// Opens the forms list: the forms hidden, as the page opens. With `params.response` (the inbox's
// openChartAction('forms', { response })), that form's answers straight away, their way back to the list.
export function openForms(patient, screen, params) {
  if (params?.response) return openAnswers(patient, screen, params.response, { sensitive: true });
  return drawForms(patient, screen, { sensitive: false });
}

// Draws the forms list, asking the server for it. `state.sensitive`: whether to show the forms; `state.notice`: a
// notice to show above, such as "Form asked for."; `state.focus`: what takes the focus instead of the heading.
async function drawForms(patient, screen, state) {
  if (!screen.element.childElementCount) draw(screen, [...head(screen, 'Pre-visit forms'), loading()], false);
  const { value: forms, failed } = await ask('chart_forms', { patient: patient.id, sensitive: state.sensitive });
  if (!forms) {
    const why = failureNotice(failed, 'Not shown.', () => drawForms(patient, screen, state));
    if (why) draw(screen, [...head(screen, 'Pre-visit forms'), why]);
    return;
  }
  const zone = forms.clinicTimeZone;
  const again = (next) => drawForms(patient, screen, next);
  const content = [...head(screen, 'Pre-visit forms')];
  if (state.notice) content.push(state.notice);
  content.push(...sensitiveNotice(forms, state, again));
  content.push(askSheet(patient, screen, forms, state, again));
  if (forms.sensitiveShown) content.push(...shownForms(patient, screen, forms, zone, state));
  if (!draw(screen, content, !state.focus)) return;
  if (state.focus) screen.element.querySelector(state.focus)?.focus();
}

function sensitiveNotice(forms, state, again) {
  const toggle = (words, sensitive) => {
    const control = button(words, () => busy(control, () => again({ sensitive, focus: '[data-sensitive-toggle]' })), 'sc-btn sc-btn--compact');
    control.dataset.sensitiveToggle = '';
    return control;
  };
  if (forms.sensitiveShown) {
    const shown = notice('Sensitive items shown.', 'Your view is logged. ', 'info');
    shown.dataset.sensitive = 'shown';
    shown.append(toggle('Hide sensitive items', false));
    return [shown];
  }
  if (forms.hidden > 0) {
    const hidden = notice('Sensitive items hidden.', `${forms.hidden} pre-visit ${forms.hidden === 1 ? 'form is' : 'forms are'} not shown. `, 'info');
    hidden.dataset.sensitive = 'hidden';
    hidden.append(toggle('Show sensitive items', true));
    return [hidden];
  }
  return [];
}

// "Ask for a form": the form, or why it isn't offered, in the page's words.
function askSheet(patient, screen, forms, state, again) {
  if (forms.ask !== 'yes') return sheet('Ask for a form', muted(WHY_NOT[forms.ask] ?? WHY_NOT['needs-server']));
  const zone = forms.clinicTimeZone;
  const appointment = select(forms.upcoming.map((a) => [a.id, `${clinicTime(a.startsAt, zone)} with ${a.clinician}`]));
  const questionnaire = select(forms.questionnaires.map((q) => [q.code, q.title]));
  const submit = el('button', { type: 'submit', className: 'sc-btn sc-btn--primary', textContent: 'Ask for form' });
  const notices = el('div');
  // Its two fields share the width (sc-formgrid), so a long appointment isn't cut short beside an empty column.
  const form = el('form', { className: 'sc-form sc-formgrid', noValidate: true }, notices,
    field('Appointment', 'appointmentId', appointment), field('Questionnaire', 'questionnaire', questionnaire),
    el('div', { className: 'sc-actions' }, submit));
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const answer = await busy(submit, () => ask('chart_ask_form', {
      patient: patient.id, appointmentId: appointment.value || null, questionnaire: questionnaire.value,
    }));
    if (!screen.isOpen()) return;
    if (answer.value) {
      const done = announced(notice(answer.value.message, '', 'success'), 'success');
      done.tabIndex = -1;
      done.dataset.done = '';
      await again({ sensitive: state.sensitive, notice: done, focus: '[data-done]' });
      return;
    }
    const fields = answer.failed.kind === 'refused' ? answer.failed.fields : {};
    showFields(form, fields);
    // The page says it once, above the form: "Not asked. Appointment and questionnaire are required."
    const why = failureNotice(Object.keys(fields).length ? { ...answer.failed, words: Object.values(fields)[0][0] } : answer.failed, 'Not asked.');
    if (!why) return;
    if (answer.failed.kind === 'unknown') {
      await again({ sensitive: state.sensitive, notice: why });
      return;
    }
    notices.replaceChildren(why);
    (form.querySelector('[aria-invalid="true"]') ?? appointment).focus();
  });
  return sheet('Ask for a form', el('div', {}, form));
}

// The forms by visit, and the scores over time, once shown.
function shownForms(patient, screen, forms, zone, state) {
  const content = [];
  if (forms.trends.length) {
    content.push(el('h3', { textContent: 'Scores over time' }), el('div', { className: 'sc-trends' }, ...forms.trends.map(trendFigure)));
  }
  content.push(el('h3', { textContent: 'Forms by visit' }));
  if (!forms.forms.length) content.push(el('p', { className: 'sc-empty', textContent: 'No pre-visit forms.' }));
  const visits = new Map();
  for (const form of forms.forms) {
    if (!visits.has(form.appointmentId)) visits.set(form.appointmentId, []);
    visits.get(form.appointmentId).push(form);
  }
  for (const [appointment, visit] of visits) {
    const first = visit[0];
    const title = el('h4', { className: 'sc-panel__title', id: `form-visit-${appointment}` },
      `${clinicTime(first.appointmentStartsAt, zone)} with ${first.appointmentClinician} `, tag(first.appointmentStatus));
    const section = el('section', { className: 'sc-panel sc-sheet' }, title,
      el('ul', { className: 'sc-list' }, ...visit.map((form) => formItem(patient, screen, form, zone, state))));
    section.setAttribute('aria-labelledby', title.id);
    content.push(section);
  }
  content.push(muted('PHQ-9 bands: Kroenke et al. 2001. GAD-7 bands: the authors\' instruction manual, except "Below mild" (under 5), which is this clinic\'s wording. Needs follow-up: 10 or more, from the authors\' manual.'));
  return content;
}

function formItem(patient, screen, form, zone, state) {
  const item = el('li', {}, el('strong', { textContent: form.title }), ' ', tag('Sensitive', 'warning'));
  item.dataset.form = form.id;
  const answered = form.response;
  if (answered) {
    item.append(el('br'));
    if (answered.score != null) {
      item.append(el('span', { textContent: `Score ${answered.score}${answered.max != null ? ` of ${answered.max}` : ''}${answered.band ? ` · ${answered.band}` : ''}` }));
    }
    if (answered.followUp) item.append(' ', tag('Needs follow-up', 'warning'));
    for (const number of answered.needsReview) item.append(' ', tag(`An answer needs review: question ${number}`, 'danger'));
    item.append(el('br'), el('span', { className: 'sc-muted', textContent: `Answered ${clinicTime(answered.answeredAt, zone)} by ${answered.answeredBy}` }));
    const open = button('Answers', () => busy(open, () => openAnswers(patient, screen, answered.id, state)), 'sc-btn sc-btn--compact');
    open.setAttribute('aria-label', `Answers: ${form.title}, ${clinicTime(answered.answeredAt, zone)}`);
    item.append(' ', el('span', { className: 'sc-list__actions' }, open));
  } else if (form.state === 'closed') {
    item.append(el('br'), el('span', { className: 'sc-muted', textContent: 'Not answered. Closed.' }));
  } else {
    item.append(el('br'), el('span', {
      className: 'sc-muted',
      textContent: `Not answered. Open from ${clinicTime(form.opensAt, zone)} until ${clinicTime(form.closesAt, zone)}${form.visitUnderWay ? ', while the visit is in progress' : ''}.`,
    }));
  }
  item.append(el('br'), el('span', { className: 'sc-muted', textContent: `Asked by ${form.requestedBy}, ${clinicTime(form.requestedAt, zone)}` }));
  return item;
}

// One form's answers, in place of the list; its way back is to the list, asked of the server again, the focus on
// the form's Answers button.
async function openAnswers(patient, screen, response, state) {
  const { value: form, failed } = await ask('chart_form_answers', { patient: patient.id, response });
  const back = () => drawForms(patient, screen, { sensitive: true, focus: `[data-form] [aria-label^="Answers"]` });
  const heading = () => {
    const [, title] = head(screen, 'Pre-visit form');
    const link = el('a', { className: 'sc-back', href: '#', textContent: 'Back to pre-visit forms' });
    link.addEventListener('click', (event) => {
      event.preventDefault();
      back();
    });
    return [el('div', { className: 'sc-pagehead' }, el('p', {}, link)), title];
  };
  if (!form) {
    const why = failureNotice(failed, 'Not shown.', () => openAnswers(patient, screen, response, state));
    if (why) draw(screen, [...heading(), why]);
    return;
  }
  const zone = form.clinicTimeZone;
  const record = el('dl', { className: 'record' },
    el('dt', { textContent: 'Questionnaire' }), el('dd', {}, `${form.title} `, tag('Sensitive', 'warning')),
    el('dt', { textContent: 'Before' }), el('dd', { textContent: `${clinicTime(form.appointmentStartsAt, zone)} with ${form.appointmentClinician}` }),
    el('dt', { textContent: 'Answered' }), el('dd', { textContent: `${clinicTime(form.answeredAt, zone)} by ${form.answeredBy}` }));
  if (form.score != null) {
    record.append(el('dt', { textContent: 'Score' }), el('dd', {},
      `${form.score}${form.max != null ? ` of ${form.max}` : ''}${form.band ? ` · ${form.band}` : ''}`,
      ...(form.followUp ? [' ', tag('Needs follow-up', 'warning')] : [])));
  }
  const section = el('section', { className: 'sc-panel sc-sheet' }, record);
  section.setAttribute('aria-label', 'The form');
  const answers = el('dl', { className: 'sc-answers' }, ...form.answers.flatMap((answer) => [
    el('dt', { textContent: answer.question }),
    el('dd', {}, answer.answer, ...(answer.score != null ? [' ', el('span', { className: 'sc-answers__score', textContent: `· score ${answer.score}` })] : [])),
  ]));
  draw(screen, [
    ...heading(),
    notice('Sensitive items shown.', 'Your view is logged.', 'info'),
    ...form.needsReview.map((question) => notice('Needs review.', `Question ${question.number}, "${question.text}".`, 'danger')),
    section,
    el('div', { className: 'sc-sheet' }, el('h3', { textContent: 'Answers' }), el('p', { textContent: form.prompt }), answers,
      ...(form.attribution ? [muted(form.attribution)] : [])),
  ]);
}

// One questionnaire's scores over time, as the page draws it (_Trend.cshtml, docs/brand: sc-trend), every place on the
// chart the server's: the band under the follow-up value, the line, each score (a diamond when it needs follow-up), the
// sentence that says what it shows, and every score in a table, so the chart is never the only way to read them.
const SVG = 'http://www.w3.org/2000/svg';

function svg(tag, attributes) {
  const element = document.createElementNS(SVG, tag);
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, String(value));
  return element;
}

function trendFigure(trend) {
  const chart = svg('svg', {
    class: 'sc-trend__chart', viewBox: `0 0 ${trend.width} ${trend.height}`, role: 'img', focusable: 'false',
    'aria-label': `Chart of ${trend.title.toLowerCase()}, described under it`,
  });
  if (trend.band) chart.append(svg('rect', { class: 'sc-trend__range', x: 0, y: trend.band.y, width: trend.width, height: trend.band.height }));
  chart.append(svg('polyline', { class: 'sc-trend__line', points: trend.line }));
  for (const point of trend.points) {
    const [x, y] = [Number(point.x), Number(point.y)];
    chart.append(point.outside
      ? svg('rect', { class: 'sc-trend__point sc-trend__point--outside', x: x - 4, y: y - 4, width: 8, height: 8, transform: `rotate(45 ${point.x} ${point.y})` })
      : svg('circle', { class: 'sc-trend__point', cx: point.x, cy: point.y, r: 3.5 }));
  }
  const summary = el('p', { className: 'sc-trend__summary', textContent: trend.summary });
  if (trend.note) summary.append(el('span', { className: 'sc-visually-hidden', textContent: ` ${trend.note}` }));
  const rows = trend.rows.map((row) => el('tr', {}, el('td', { className: 'sc-table__mono', textContent: row.taken }), el('td', { className: 'sc-table__mono', textContent: row.value })));
  const figure = el('figure', { className: 'sc-trend' }, el('figcaption', { className: 'sc-trend__title', textContent: trend.title }), chart, summary,
    el('details', { className: 'sc-trend__values' }, el('summary', { textContent: 'The values as a table' }), el('div', { className: 'sc-table-wrap' },
      el('table', { className: 'sc-table' }, el('thead', {}, el('tr', {}, el('th', { scope: 'col', textContent: `Taken (${trend.clockName})` }), el('th', { scope: 'col', textContent: 'Value' }))),
        el('tbody', {}, ...rows)))));
  figure.dataset.trend = trend.code;
  return figure;
}
