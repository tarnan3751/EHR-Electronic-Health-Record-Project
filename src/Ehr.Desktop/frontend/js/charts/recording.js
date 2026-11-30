// A recording on the open chart: up to 60 seconds of audio, saved here for transcription once a server answers.
// Never a fixed recording format (AGENTS.md): the web view's own, normalized on the server.

import { byId } from '../dom.js';
import { call, invoke } from '../tauri.js';
import { offlineAvailable, reopenChart, selectedPatient } from './state.js';

let recording = null;

// A recording holds the lock off while it lasts (src-tauri/src/lock.rs), and counts as activity.
export function holdLock(active) {
  invoke('recording', { active }).catch(() => {});
}

export function cancelRecording() {
  if (!recording) return;
  holdLock(false);
  recording.cancelled = true;
  if (recording.recorder && recording.recorder.state !== 'inactive') recording.recorder.stop();
  recording = null;
  byId('record-audio').textContent = 'Record audio';
  byId('record-audio').disabled = false;
  byId('recording-message').textContent = '';
}

// A recording never runs out of sight: leaving the chart stops and saves it, or ends one that hasn't started.
export function stopOrCancelRecording() {
  if (recording?.recorder?.state === 'recording') recording.recorder.stop();
  else cancelRecording();
}

byId('record-audio').addEventListener('click', async () => {
  const control = byId('record-audio');
  const message = byId('recording-message');
  if (recording?.recorder?.state === 'recording') {
    recording.recorder.stop();
    return;
  }
  const patient = selectedPatient;
  if (!offlineAvailable || !patient || recording) return;
  const capture = { cancelled: false, recorder: null };
  recording = capture;
  control.disabled = true;
  let stream;
  try {
    stream = await navigator.mediaDevices.getUserMedia({ audio: true });
    if (capture.cancelled || selectedPatient !== patient) {
      stream.getTracks().forEach((track) => track.stop());
      return;
    }

    const recorder = new MediaRecorder(stream);
    capture.recorder = recorder;
    const parts = [];
    recorder.addEventListener('dataavailable', ({ data }) => {
      if (data.size) parts.push(data);
    });
    recorder.addEventListener('error', () => {
      capture.cancelled = true;
      message.textContent = 'Recording failed.';
    });
    let timer;
    recorder.addEventListener('stop', async () => {
      clearTimeout(timer);
      stream.getTracks().forEach((track) => track.stop());
      if (recording === capture) control.disabled = true;
      try {
        if (capture.cancelled || selectedPatient !== patient) return;
        const type = parts[0]?.type || recorder.mimeType;
        const audio = new Blob(parts, { type });
        if (audio.size === 0 || audio.size > 8 * 1024 * 1024) {
          message.textContent = 'Not saved. The recording is empty or too large.';
          return;
        }
        message.textContent = 'Saving recording…';
        const bytes = Array.from(new Uint8Array(await audio.arrayBuffer()));
        if (capture.cancelled || selectedPatient !== patient) return;
        const saved = await call('save_recording', { patient, mediaType: type, audio: bytes });
        if (recording !== capture) return;
        message.textContent = saved === undefined ? 'Recording not saved.' : 'Recording saved.';
        if (saved !== undefined) await reopenChart(patient);
      } finally {
        holdLock(false);
        if (recording === capture) {
          recording = null;
          control.textContent = 'Record audio';
          control.disabled = false;
        }
      }
    });
    recorder.start();
    holdLock(true);
    timer = setTimeout(() => {
      if (recorder.state === 'recording') recorder.stop();
    }, 60_000);
    control.textContent = 'Stop and save';
    control.disabled = false;
    message.textContent = 'Recording. Stops at 60 seconds.';
  } catch {
    holdLock(false);
    stream?.getTracks().forEach((track) => track.stop());
    if (recording === capture) {
      recording = null;
      control.disabled = false;
      message.textContent = 'Microphone unavailable. Check the microphone permission.';
    }
  }
});
