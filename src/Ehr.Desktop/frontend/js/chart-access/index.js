// The chart's "Patient portal" actions (patients/actions.js), in the web chart's order and words: its pre-visit forms,
// the people who can see the record, and issuing an enrollment code. main.js imports this once.

import { registerChartAction } from '../patients/actions.js';
import { openEnrollment } from './enrollment.js';
import { openForms } from './forms.js';
import { openProxies } from './proxies.js';

// 'forms': the inbox opens a form's answers with openChartAction('forms', { response }).
registerChartAction({ id: 'forms', label: 'Pre-visit forms', open: openForms });
registerChartAction({ id: 'proxies', label: 'People who can see this record', open: openProxies });
registerChartAction({ id: 'portal-enrollment-code', label: 'Issue an enrollment code', open: openEnrollment, needsPanel: true });
