// The Offline charts view, for the registry (views.js): a clinician's panel of charts, read offline, with drafts and
// recordings written on them. Its parts are in this folder: panel.js, chart.js, drafts.js, recording.js.

import { byId } from '../dom.js';
import { refreshChart } from './chart.js';
import { renderOfflineAccess, setChartsUpdated } from './panel.js';
import { stopOrCancelRecording } from './recording.js';

export const chartsView = {
  id: 'charts-view',
  // An administrator's sign-in has no offline charts: neither the view nor its link.
  clinicianOnly: true,
  leave: stopOrCancelRecording,
  render(view, signedIn) {
    // Only a clinician is told the offline charts can't be opened: no one else is offered them.
    renderOfflineAccess(view.offlineAvailable, signedIn && view.lock.clinician);
    setChartsUpdated(view.chartsUpdated);
    byId('clinical-waiting').textContent = view.clinicalWaiting
      ? `${view.clinicalWaiting} ${view.clinicalWaiting === 1 ? 'draft or recording' : 'drafts or recordings'} waiting.`
      : 'No drafts or recordings waiting.';
    refreshChart();
  },
};
