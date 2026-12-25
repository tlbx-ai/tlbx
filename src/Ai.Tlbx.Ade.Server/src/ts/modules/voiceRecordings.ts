/**
 * Meeting Audio Recordings panel for Watch / Phone recordings stored on the tlbx server.
 * Supports playback, on-demand OpenAI transcription, copy, send-to-session, and delete.
 */
import { t } from './i18n';
import { $activeSessionId } from '../stores';

export interface RecordingEntry {
  id: string;
  title: string;
  fileName: string;
  contentType: string;
  sizeBytes: number;
  durationSeconds: number;
  createdAt: string;
  source: string;
  transcript?: string | null;
  transcriptStatus: string;
  transcriptError?: string | null;
  transcribedAt?: string | null;
}

let modalEl: HTMLDivElement | null = null;
let listEl: HTMLDivElement | null = null;
let recordingsCache: RecordingEntry[] = [];

function formatDuration(sec: number): string {
  const safe = Math.max(0, Math.floor(sec));
  const h = Math.floor(safe / 3600);
  const m = Math.floor((safe % 3600) / 60);
  const s = safe % 60;
  const mm = String(m).padStart(2, '0');
  const ss = String(s).padStart(2, '0');
  return h > 0 ? `${h}:${mm}:${ss}` : `${mm}:${ss}`;
}

function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(0)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

function updateBadge(items: RecordingEntry[]): void {
  const badge = document.getElementById('voice-recordings-badge');
  if (!badge) return;
  const untranscribed = items.filter((r) => r.transcriptStatus !== 'done').length;
  const count = untranscribed > 0 ? untranscribed : items.length;
  badge.textContent = count > 0 ? String(count) : '';
  badge.classList.toggle('hidden', count === 0);
}

export async function refreshRecordingsCount(): Promise<RecordingEntry[]> {
  try {
    const res = await fetch('/api/ai/recordings', { cache: 'no-store' });
    if (!res.ok) return [];
    const data = (await res.json()) as { recordings?: RecordingEntry[] };
    recordingsCache = Array.isArray(data.recordings) ? data.recordings : [];
    updateBadge(recordingsCache);
    if (modalEl && !modalEl.classList.contains('hidden')) {
      renderList();
    }
    return recordingsCache;
  } catch {
    return [];
  }
}

function ensureModal(): void {
  if (modalEl) return;
  const overlay = document.createElement('div');
  overlay.id = 'voice-recordings-modal';
  overlay.className = 'voice-recordings-overlay hidden';
  overlay.addEventListener('click', (ev) => {
    if (ev.target === overlay) closeRecordingsModal();
  });

  const dialog = document.createElement('div');
  dialog.className = 'voice-recordings-dialog';

  const header = document.createElement('div');
  header.className = 'voice-recordings-header';
  const title = document.createElement('h3');
  title.textContent = t('recordings.title');
  const closeBtn = document.createElement('button');
  closeBtn.type = 'button';
  closeBtn.className = 'voice-recordings-close';
  closeBtn.textContent = '×';
  closeBtn.setAttribute('aria-label', 'Close');
  closeBtn.addEventListener('click', closeRecordingsModal);
  header.append(title, closeBtn);

  const body = document.createElement('div');
  body.className = 'voice-recordings-list';
  dialog.append(header, body);
  overlay.append(dialog);
  document.body.append(overlay);

  modalEl = overlay;
  listEl = body;
}

function closeRecordingsModal(): void {
  modalEl?.classList.add('hidden');
}

async function transcribeRecording(id: string): Promise<void> {
  const idx = recordingsCache.findIndex((r) => r.id === id);
  const current = idx >= 0 ? recordingsCache[idx] : undefined;
  if (current) {
    recordingsCache[idx] = { ...current, transcriptStatus: 'transcribing', transcriptError: null };
    renderList();
  }
  try {
    const res = await fetch(`/api/ai/recordings/${encodeURIComponent(id)}/transcribe`, {
      method: 'POST',
    });
    if (!res.ok) {
      const errText = await res.text().catch(() => '');
      const existing = idx >= 0 ? recordingsCache[idx] : undefined;
      if (existing) {
        recordingsCache[idx] = {
          ...existing,
          transcriptStatus: 'error',
          transcriptError: errText || `HTTP ${res.status}`,
        };
      }
    } else {
      const updated = (await res.json()) as RecordingEntry;
      if (idx >= 0) recordingsCache[idx] = updated;
    }
  } catch {
    const existing = idx >= 0 ? recordingsCache[idx] : undefined;
    if (existing) {
      recordingsCache[idx] = {
        ...existing,
        transcriptStatus: 'error',
        transcriptError: t('recordings.error'),
      };
    }
  }
  updateBadge(recordingsCache);
  renderList();
}

async function deleteRecording(id: string): Promise<void> {
  try {
    const res = await fetch(`/api/ai/recordings/${encodeURIComponent(id)}`, { method: 'DELETE' });
    if (res.ok) {
      recordingsCache = recordingsCache.filter((r) => r.id !== id);
      updateBadge(recordingsCache);
      renderList();
    }
  } catch {
    // ignore network error
  }
}

async function sendTranscriptToActiveSession(rec: RecordingEntry): Promise<boolean> {
  const sessionId = $activeSessionId.get();
  if (!sessionId || !rec.transcript) return false;
  const prompt = `[Meeting: ${rec.title} (${formatDuration(rec.durationSeconds)})]\n\n${rec.transcript}`;
  const res = await fetch(`/api/sessions/${encodeURIComponent(sessionId)}/input/prompt`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ prompt, submit: true }),
  });
  return res.ok;
}

function renderList(): void {
  if (!listEl) return;
  listEl.replaceChildren();
  if (recordingsCache.length === 0) {
    const empty = document.createElement('div');
    empty.className = 'voice-recordings-empty';
    empty.textContent = t('recordings.empty');
    listEl.append(empty);
    return;
  }

  for (const rec of recordingsCache) {
    const card = document.createElement('div');
    card.className = 'voice-recording-card';

    const top = document.createElement('div');
    top.className = 'voice-recording-top';
    const titleEl = document.createElement('div');
    titleEl.className = 'voice-recording-title';
    titleEl.textContent = rec.title;
    const metaEl = document.createElement('div');
    metaEl.className = 'voice-recording-meta';
    const created = new Date(rec.createdAt);
    const timeLabel = Number.isNaN(created.getTime()) ? '' : created.toLocaleString();
    metaEl.textContent = `${formatDuration(rec.durationSeconds)} · ${formatSize(rec.sizeBytes)} · ${rec.source}${timeLabel ? ` · ${timeLabel}` : ''}`;
    top.append(titleEl, metaEl);

    const audio = document.createElement('audio');
    audio.className = 'voice-recording-audio';
    audio.controls = true;
    audio.preload = 'none';
    audio.src = `/api/ai/recordings/${encodeURIComponent(rec.id)}/audio`;

    const actions = document.createElement('div');
    actions.className = 'voice-recording-actions';

    const transcribeBtn = document.createElement('button');
    transcribeBtn.type = 'button';
    transcribeBtn.className = 'voice-recording-btn primary';
    transcribeBtn.disabled = rec.transcriptStatus === 'transcribing';
    transcribeBtn.textContent =
      rec.transcriptStatus === 'transcribing'
        ? t('recordings.transcribing')
        : t('recordings.transcribe');
    transcribeBtn.addEventListener('click', () => {
      void transcribeRecording(rec.id);
    });
    actions.append(transcribeBtn);

    if (rec.transcript) {
      const copyBtn = document.createElement('button');
      copyBtn.type = 'button';
      copyBtn.className = 'voice-recording-btn';
      copyBtn.textContent = t('recordings.copy');
      copyBtn.addEventListener('click', () => {
        void navigator.clipboard.writeText(rec.transcript ?? '').then(() => {
          copyBtn.textContent = t('recordings.copied');
          setTimeout(() => {
            copyBtn.textContent = t('recordings.copy');
          }, 1500);
        });
      });
      actions.append(copyBtn);

      if ($activeSessionId.get()) {
        const sendBtn = document.createElement('button');
        sendBtn.type = 'button';
        sendBtn.className = 'voice-recording-btn';
        sendBtn.textContent = t('recordings.sendToSession');
        sendBtn.addEventListener('click', () => {
          sendBtn.disabled = true;
          void sendTranscriptToActiveSession(rec).then((ok) => {
            if (ok) closeRecordingsModal();
            else sendBtn.disabled = false;
          });
        });
        actions.append(sendBtn);
      }
    }

    const delBtn = document.createElement('button');
    delBtn.type = 'button';
    delBtn.className = 'voice-recording-btn danger';
    delBtn.textContent = t('recordings.delete');
    delBtn.addEventListener('click', () => {
      void deleteRecording(rec.id);
    });
    actions.append(delBtn);

    card.append(top, audio, actions);

    if (rec.transcript) {
      const pre = document.createElement('div');
      pre.className = 'voice-recording-transcript';
      pre.textContent = rec.transcript;
      card.append(pre);
    } else if (rec.transcriptStatus === 'error' && rec.transcriptError) {
      const err = document.createElement('div');
      err.className = 'voice-recording-error';
      err.textContent = rec.transcriptError;
      card.append(err);
    }

    listEl.append(card);
  }
}

export function openRecordingsModal(): void {
  ensureModal();
  modalEl?.classList.remove('hidden');
  renderList();
  void refreshRecordingsCount();
}

export function bindRecordingsEvents(): void {
  document.getElementById('btn-voice-recordings')?.addEventListener('click', () => {
    openRecordingsModal();
  });
  window.addEventListener('tlbx:recordings-changed', () => {
    void refreshRecordingsCount();
  });
}
