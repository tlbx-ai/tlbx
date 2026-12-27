/**
 * Historyion Client
 *
 * Records audio via webAudioAccess.js, then POSTs raw PCM16
 * to the tlbx /api/ai/transcribe endpoint.
 */

import { requireNativeAudioConsent } from '../appServerControl/nativeAiConsent';
import { createLogger } from '../logging';

const log = createLogger('transcription');

interface Recording {
  chunks: ArrayBuffer[];
  phase: 'initializing' | 'starting' | 'recording';
  complete: (text: string) => void;
}

let active: Recording | null = null;

export function startHistoryion(
  _onDelta: (text: string) => void,
  onCompleted: (text: string) => void,
  onFailure?: () => void,
): void {
  if (active) return;
  const recording: Recording = { chunks: [], phase: 'initializing', complete: onCompleted };
  active = recording;
  void startCapture(recording).catch((error: unknown) => {
    if (active !== recording) return;
    active = null;
    log.error(() => 'Recording startup failed: ' + String(error));
    onFailure?.();
  });
}

async function startCapture(recording: Recording): Promise<void> {
  const initialized = await window.initAudioWithUserInteraction?.();
  if (active !== recording) return;
  if (initialized === false || !window.startRecording) throw new Error('Audio unavailable');
  recording.phase = 'starting';
  const success = await window.startRecording(
    (audio: string) => recording.chunks.push(base64ToArrayBuffer(audio)),
    500,
    null,
    24000,
  );
  if (active !== recording) return;
  if (!success) throw new Error('Recording failed to start');
  recording.phase = 'recording';
}

export async function stopHistoryion(): Promise<void> {
  const recording = active;
  if (!recording) return;
  active = null;
  try {
    if (recording.phase !== 'initializing') await window.stopRecording?.();
    if (!recording.chunks.length) return;
    const pcmData = concatenateBuffers(recording.chunks);
    await requireNativeAudioConsent();
    const response = await fetch('/api/ai/transcribe', {
      method: 'POST',
      headers: { 'Content-Type': 'application/octet-stream' },
      body: pcmData,
    });
    if (!response.ok) throw new Error(String(response.status));
    const result = (await response.json()) as { text?: string };
    if (result.text) recording.complete(result.text);
  } catch (error) {
    log.error(() => 'Transcription failed: ' + String(error));
  }
}

function base64ToArrayBuffer(base64: string): ArrayBuffer {
  const binaryString = atob(base64);
  const bytes = new Uint8Array(binaryString.length);
  for (let i = 0; i < binaryString.length; i++) {
    bytes[i] = binaryString.charCodeAt(i);
  }
  return bytes.buffer;
}

function concatenateBuffers(buffers: ArrayBuffer[]): ArrayBuffer {
  const totalLength = buffers.reduce((sum, b) => sum + b.byteLength, 0);
  const result = new Uint8Array(totalLength);
  let offset = 0;
  for (const buf of buffers) {
    result.set(new Uint8Array(buf), offset);
    offset += buf.byteLength;
  }
  return result.buffer;
}
