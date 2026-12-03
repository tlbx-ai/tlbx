import {
  interruptAppServerControlTurn,
  sendAppServerControlTurn,
  type AppServerControlHistorySnapshot,
} from '../../api/client';
import { t } from '../i18n';

function isCompactViewport(): boolean {
  return typeof window !== 'undefined' && window.innerWidth <= 768;
}

const tileDrafts = new Map<string, string>();
const tileSubmitting = new Set<string>();

function isTurnBusy(snapshot: AppServerControlHistorySnapshot | null): boolean {
  const state = (snapshot?.currentTurn.state ?? '').toLowerCase();
  return (
    state === 'running' || state === 'in_progress' || state === 'working' || state === 'starting'
  );
}

function formatTileMeta(snapshot: AppServerControlHistorySnapshot | null): string {
  if (!snapshot) return '';
  const name = snapshot.session.agentName || snapshot.provider || '';
  const model = snapshot.quickSettings.model || snapshot.currentTurn.model || '';
  if (name && model) return `${name} · ${model}`;
  return name || model;
}

function autoResizeTextarea(textarea: HTMLTextAreaElement): void {
  textarea.style.height = 'auto';
  const nextHeight = Math.min(112, Math.max(34, textarea.scrollHeight));
  textarea.style.height = `${nextHeight}px`;
}

export function clearAgentTileComposerDraft(sessionId: string): void {
  tileDrafts.delete(sessionId);
  tileSubmitting.delete(sessionId);
}

export function syncAgentTileComposer(
  panel: HTMLDivElement,
  sessionId: string,
  snapshot: AppServerControlHistorySnapshot | null,
  isTiled: boolean,
  onFocusTile: (sessionId: string) => void,
): void {
  const shell = panel.querySelector<HTMLElement>('[data-agent-field="composer-shell"]');
  const host = panel.querySelector<HTMLElement>('[data-agent-field="composer-host"]');
  const interruption = panel.querySelector<HTMLElement>(
    '[data-agent-field="composer-interruption"]',
  );
  if (!shell || !host) {
    return;
  }

  const showTileComposer = isTiled && !isCompactViewport();
  let box = host.querySelector<HTMLElement>('.agent-tile-composer');

  if (!showTileComposer) {
    if (box) {
      box.hidden = true;
    }
    const interruptionVisible = Boolean(interruption && !interruption.hidden);
    shell.hidden = !interruptionVisible;
    return;
  }

  if (!box) {
    box = document.createElement('div');
    box.className = 'agent-tile-composer';
    box.dataset.sessionId = sessionId;

    const inputRow = document.createElement('div');
    inputRow.className = 'agent-tile-composer-row';

    const textarea = document.createElement('textarea');
    textarea.className = 'agent-tile-composer-input';
    textarea.rows = 1;
    textarea.placeholder = t('smartInput.placeholder') || 'Send a prompt…';
    textarea.value = tileDrafts.get(sessionId) ?? '';

    const actions = document.createElement('div');
    actions.className = 'agent-tile-composer-actions';

    const stopBtn = document.createElement('button');
    stopBtn.type = 'button';
    stopBtn.className = 'agent-tile-composer-btn agent-tile-composer-stop';
    stopBtn.title = t('smartInput.stop') || 'Stop';
    stopBtn.textContent = '■';
    stopBtn.hidden = true;

    const sendBtn = document.createElement('button');
    sendBtn.type = 'button';
    sendBtn.className = 'agent-tile-composer-btn agent-tile-composer-send';
    sendBtn.title = t('smartInput.send') || 'Send';
    sendBtn.textContent = '➤';

    actions.append(stopBtn, sendBtn);
    inputRow.append(textarea, actions);

    const metaRow = document.createElement('div');
    metaRow.className = 'agent-tile-composer-meta';

    box.append(inputRow, metaRow);
    host.appendChild(box);

    const doSubmit = async (): Promise<void> => {
      const targetId = box?.dataset.sessionId ?? sessionId;
      const text = textarea.value.trim();
      if (!text || tileSubmitting.has(targetId)) {
        return;
      }

      tileSubmitting.add(targetId);
      sendBtn.disabled = true;
      try {
        await sendAppServerControlTurn(targetId, { text, attachments: [] });
        textarea.value = '';
        tileDrafts.delete(targetId);
        autoResizeTextarea(textarea);
      } catch {
        // Keep draft intact on failure so user does not lose text.
      } finally {
        tileSubmitting.delete(targetId);
        sendBtn.disabled = false;
      }
    };

    textarea.addEventListener('focus', () => {
      onFocusTile(box?.dataset.sessionId ?? sessionId);
    });
    textarea.addEventListener('input', () => {
      tileDrafts.set(box?.dataset.sessionId ?? sessionId, textarea.value);
      autoResizeTextarea(textarea);
    });
    textarea.addEventListener('keydown', (event) => {
      if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
        event.preventDefault();
        void doSubmit();
      }
    });
    sendBtn.addEventListener('click', (event) => {
      event.stopPropagation();
      onFocusTile(box?.dataset.sessionId ?? sessionId);
      void doSubmit();
    });
    stopBtn.addEventListener('click', (event) => {
      event.stopPropagation();
      const targetId = box?.dataset.sessionId ?? sessionId;
      onFocusTile(targetId);
      void interruptAppServerControlTurn(targetId, {}).catch(() => {});
    });
  }

  box.dataset.sessionId = sessionId;
  box.hidden = false;
  shell.hidden = false;

  const stopBtn = box.querySelector<HTMLButtonElement>('.agent-tile-composer-stop');
  const sendBtn = box.querySelector<HTMLButtonElement>('.agent-tile-composer-send');
  const metaRow = box.querySelector<HTMLElement>('.agent-tile-composer-meta');
  const busy = isTurnBusy(snapshot);
  if (stopBtn) {
    stopBtn.hidden = !busy;
  }
  if (sendBtn) {
    sendBtn.disabled = tileSubmitting.has(sessionId);
  }
  if (metaRow) {
    metaRow.textContent = formatTileMeta(snapshot);
  }
}
