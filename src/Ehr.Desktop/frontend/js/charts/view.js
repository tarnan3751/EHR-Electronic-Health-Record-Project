// The Offline charts view, for the registry (views.js): a clinician's panel of charts, read offline, with drafts and
// recordings written on them. Its parts are in this folder: panel.js, chart.js, drafts.js, recording.js.

import { byId, setText } from '../dom.js';
import { refreshChart } from './chart.js';
import { renderOfflineAccess, setChartsUpdated } from './panel.js';
import { stopOrCancelRecording } from './recording.js';

export const chartsView = {
  id: 'charts-view',
  // An administrator's sign-in has no offline charts: neither the view nor its link.
  for: 'clinician',
  // Left: a recording never runs out of sight, and the answers to what was done here are over (the chart open, and
  // what is typed in its draft box, stay as they are).
  leave() {
    stopOrCancelRecording();
    byId('download-answer').replaceChildren();
    byId('draft-answer').replaceChildren();
  },
  // The open chart is read again only while it is in sight: as the view comes into sight, and on each redraw then.
  shown: refreshChart,
  render(view, signedIn) {
    // Only a clinician is told the offline charts can't be opened: no one else is offered them.
    renderOfflineAccess(view.offlineAvailable, signedIn && view.lock.clinician);
    setChartsUpdated(view.chartsUpdated);
    // A live region beside when the charts were downloaded: how many drafts and recordings are waiting, when any are
    // (docs/brand: "2 drafts or recordings waiting."). Written only when the count changes, so it isn't announced
    // again on every redraw.
    setText(byId('clinical-waiting'), view.clinicalWaiting
      ? `${view.clinicalWaiting} ${view.clinicalWaiting === 1 ? 'draft or recording' : 'drafts or recordings'} waiting.`
      : '');
    if (!byId('charts-view').hidden) refreshChart();
  },
};
