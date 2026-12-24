import {
  interruptAppServerControlTurn,
  sendAppServerControlTurn,
  type AppServerControlAttachmentReference,
  type AppServerControlHistorySnapshot,
} from '../../api/client';
import { createAppServerControlTurnRequest } from '../appServerControl/input';
import { t } from '../i18n';
import {
  closeTiledPopovers,
  executeAgentSlashCommand,
  registerTiledComposerHooks,
  toggleTiledAppServerControlSettingsBar,
  toggleTiledToolsPanel,
} from '../smartInput/smartInput';
import { AgentCommandPalette } from '../smartInput/agentCommandPalette';
import { showDropToast, uploadFile } from '../terminal';

function isCompactViewport(): boolean {
  return typeof window !== 'undefined' && window.innerWidth <= 768;
}

interface TileDraftAttachment {
  id: string;
  kind: 'image' | 'file';
  path: string;
  displayName: string;
  mimeType: string;
}

const tileDrafts = new Map<string, string>();
const tileAttachments = new Map<string, TileDraftAttachment[]>();
const tileSubmitting = new Set<string>();
const tileBoxes = new Map<string, HTMLElement>();
let hooksRegistered = false;

function isTurnBusy(snapshot: AppServerControlHistorySnapshot | null): boolean {
  const state = (snapshot?.currentTurn.state ?? '').toLowerCase();
  return (
    state === 'running' || state === 'in_progress' || state === 'working' || state === 'starting'
  );
}

function formatTileMeta(snapshot: AppServerControlHistorySnapshot | null): string {
  if (!snapshot) return t('smartInput.fieldModel') || 'Model & Settings';
  const name = snapshot.session.agentName || snapshot.provider || '';
  const model = snapshot.quickSettings.model || snapshot.currentTurn.model || '';
  if (name && model) return `${name} · ${model}`;
  return name || model || t('smartInput.fieldModel') || 'Model & Settings';
}

function autoResizeTextarea(textarea: HTMLTextAreaElement): void {
  textarea.style.height = 'auto';
  const nextHeight = Math.min(112, Math.max(34, textarea.scrollHeight));
  textarea.style.height = `${nextHeight}px`;
}

function renderTileAttachments(sessionId: string): void {
  const box = tileBoxes.get(sessionId);
  if (!box) return;
  const host = box.querySelector<HTMLElement>('.agent-tile-composer-attachments');
  if (!host) return;

  const items = tileAttachments.get(sessionId) ?? [];
  host.replaceChildren();
  host.hidden = items.length === 0;
  for (const item of items) {
    const chip = document.createElement('span');
    chip.className = 'agent-tile-composer-attachment-chip';

    const label = document.createElement('span');
    label.className = 'agent-tile-composer-attachment-name';
    label.textContent = item.displayName;
    label.title = item.displayName;

    const removeBtn = document.createElement('button');
    removeBtn.type = 'button';
    removeBtn.className = 'agent-tile-composer-attachment-remove';
    removeBtn.setAttribute('aria-label', t('common.remove') || 'Remove');
    removeBtn.textContent = '×';
    removeBtn.addEventListener('click', (event) => {
      event.stopPropagation();
      const next = (tileAttachments.get(sessionId) ?? []).filter((entry) => entry.id !== item.id);
      if (next.length > 0) {
        tileAttachments.set(sessionId, next);
      } else {
        tileAttachments.delete(sessionId);
      }
      renderTileAttachments(sessionId);
    });

    chip.append(label, removeBtn);
    host.appendChild(chip);
  }
}

function ensureTiledComposerHooks(): void {
  if (hooksRegistered) return;
  hooksRegistered = true;

  registerTiledComposerHooks({
    insertText: (sessionId, text) => {
      const box = tileBoxes.get(sessionId);
      if (!box || box.hidden) return false;
      const textarea = box.querySelector<HTMLTextAreaElement>('.agent-tile-composer-input');
      if (!textarea) return false;

      const start = textarea.selectionStart;
      const end = textarea.selectionEnd;
      const nextValue = `${textarea.value.slice(0, start)}${text}${textarea.value.slice(end)}`;
      textarea.value = nextValue;
      const cursor = start + text.length;
      textarea.selectionStart = cursor;
      textarea.selectionEnd = cursor;
      tileDrafts.set(sessionId, nextValue);
      autoResizeTextarea(textarea);
      textarea.focus();
      return true;
    },
    onFilesSelected: async (sessionId, files) => {
      const box = tileBoxes.get(sessionId);
      if (!box || box.hidden) return false;

      let errorMessage: string | null = null;
      const results = await Promise.all(
        files.map(async (file) => ({
          file,
          uploadedPath: await uploadFile(sessionId, file),
        })),
      );
      const next = [...(tileAttachments.get(sessionId) ?? [])];
      for (const { file, uploadedPath } of results) {
        if (!uploadedPath) {
          errorMessage ??= `${t('smartInput.attachmentUploadFailed')}: ${file.name}`;
          continue;
        }
        const isImage = file.type.startsWith('image/');
        next.push({
          id: `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
          kind: isImage ? 'image' : 'file',
          path: uploadedPath,
          displayName: file.name,
          mimeType: file.type || 'application/octet-stream',
        });
      }
      if (next.length > 0) {
        tileAttachments.set(sessionId, next);
      }
      renderTileAttachments(sessionId);
      if (errorMessage) {
        showDropToast(errorMessage);
        return 'failed';
      }
      return true;
    },
  });
}

export function clearAgentTileComposerDraft(sessionId: string): void {
  tileDrafts.delete(sessionId);
  tileAttachments.delete(sessionId);
  tileSubmitting.delete(sessionId);
  tileBoxes.delete(sessionId);
}

function createAgentTileComposerBox(
  sessionId: string,
  onFocusTile: (sessionId: string) => void,
): HTMLElement {
  const box = document.createElement('div');
  box.className = 'agent-tile-composer';
  box.dataset.sessionId = sessionId;

  const popoverHost = document.createElement('div');
  popoverHost.className = 'agent-tile-composer-popover-host';

  const attachmentsHost = document.createElement('div');
  attachmentsHost.className = 'agent-tile-composer-attachments';
  attachmentsHost.hidden = true;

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

  const toolsBtn = document.createElement('button');
  toolsBtn.type = 'button';
  toolsBtn.className = 'agent-tile-composer-btn agent-tile-composer-tools';
  toolsBtn.title = t('smartInput.tools') || 'Tools';
  toolsBtn.setAttribute('aria-label', t('smartInput.tools') || 'Tools');
  toolsBtn.setAttribute('aria-haspopup', 'menu');
  toolsBtn.setAttribute('aria-expanded', 'false');
  toolsBtn.innerHTML =
    '<svg viewBox="0 0 24 24" width="16" height="16" aria-hidden="true" focusable="false"><path d="M12 5v14M5 12h14" stroke="currentColor" stroke-width="2.35" stroke-linecap="round"/></svg>';

  actions.append(stopBtn, sendBtn, toolsBtn);
  inputRow.append(textarea, actions);

  const metaRow = document.createElement('div');
  metaRow.className = 'agent-tile-composer-meta-row';

  const settingsBtn = document.createElement('button');
  settingsBtn.type = 'button';
  settingsBtn.className = 'agent-tile-composer-settings-toggle';
  settingsBtn.title = t('smartInput.quickSettings') || 'Model & Settings';
  settingsBtn.setAttribute('aria-haspopup', 'dialog');
  settingsBtn.setAttribute('aria-expanded', 'false');

  const settingsLabel = document.createElement('span');
  settingsLabel.className = 'agent-tile-composer-meta';

  const settingsChevron = document.createElement('span');
  settingsChevron.className = 'agent-tile-composer-settings-chevron';
  settingsChevron.setAttribute('aria-hidden', 'true');
  settingsChevron.innerHTML =
    '<svg viewBox="0 0 16 16" width="12" height="12" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M4 10l4-4 4 4"/></svg>';

  settingsBtn.append(settingsLabel, settingsChevron);
  metaRow.appendChild(settingsBtn);

  box.append(popoverHost, attachmentsHost, inputRow, metaRow);

  const getTargetSessionId = (): string => box.dataset.sessionId ?? sessionId;
  const tilePalette = new AgentCommandPalette((targetId, command) => {
    if (command.local && !command.requiresArgs) {
      textarea.value = '';
      tileDrafts.delete(targetId);
      autoResizeTextarea(textarea);
      void executeAgentSlashCommand(targetId, `/${command.name}`).catch((error: unknown) => {
        showDropToast(error instanceof Error ? error.message : String(error));
      });
    } else {
      const next = `/${command.name}${command.inputHint || command.acceptsArgs ? ' ' : ''}`;
      textarea.value = next;
      tileDrafts.set(targetId, next);
      autoResizeTextarea(textarea);
      textarea.focus();
    }
  });

  const doSubmit = async (): Promise<void> => {
    const targetId = getTargetSessionId();
    const text = textarea.value.trim();
    const draftFiles = tileAttachments.get(targetId) ?? [];
    if ((!text && draftFiles.length === 0) || tileSubmitting.has(targetId)) {
      return;
    }

    tilePalette.close();
    if (draftFiles.length === 0 && text.startsWith('/')) {
      tileSubmitting.add(targetId);
      sendBtn.disabled = true;
      closeTiledPopovers();
      try {
        const handled = await executeAgentSlashCommand(targetId, text);
        if (handled) {
          textarea.value = '';
          tileDrafts.delete(targetId);
          autoResizeTextarea(textarea);
          return;
        }
      } catch (error) {
        showDropToast(error instanceof Error ? error.message : String(error));
        return;
      } finally {
        tileSubmitting.delete(targetId);
        sendBtn.disabled = false;
      }
    }

    tileSubmitting.add(targetId);
    sendBtn.disabled = true;
    closeTiledPopovers();
    try {
      const attachmentsPayload: AppServerControlAttachmentReference[] = draftFiles.map((item) => ({
        kind: item.kind,
        path: item.path,
        displayName: item.displayName,
        mimeType: item.mimeType,
      }));
      const request = createAppServerControlTurnRequest(text, attachmentsPayload, targetId);
      await sendAppServerControlTurn(targetId, request);
      textarea.value = '';
      tileDrafts.delete(targetId);
      tileAttachments.delete(targetId);
      renderTileAttachments(targetId);
      autoResizeTextarea(textarea);
    } catch {
      // Keep draft intact on failure so user does not lose text.
    } finally {
      tileSubmitting.delete(targetId);
      sendBtn.disabled = false;
    }
  };

  textarea.addEventListener('focus', () => {
    onFocusTile(getTargetSessionId());
  });
  textarea.addEventListener('input', () => {
    const targetId = getTargetSessionId();
    tileDrafts.set(targetId, textarea.value);
    autoResizeTextarea(textarea);
    const hasFiles = (tileAttachments.get(targetId)?.length ?? 0) > 0;
    if (hasFiles) tilePalette.close();
    else tilePalette.update(targetId, textarea.value, box);
  });
  textarea.addEventListener('keydown', (event) => {
    if (tilePalette.keydown(event)) {
      return;
    }
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      void doSubmit();
    }
  });
  sendBtn.addEventListener('click', (event) => {
    event.stopPropagation();
    onFocusTile(getTargetSessionId());
    void doSubmit();
  });
  stopBtn.addEventListener('click', (event) => {
    event.stopPropagation();
    const targetId = getTargetSessionId();
    onFocusTile(targetId);
    void interruptAppServerControlTurn(targetId, {}).catch(() => {});
  });
  toolsBtn.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    const targetId = getTargetSessionId();
    onFocusTile(targetId);
    toggleTiledToolsPanel(targetId, popoverHost, toolsBtn);
  });
  settingsBtn.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    const targetId = getTargetSessionId();
    onFocusTile(targetId);
    toggleTiledAppServerControlSettingsBar(targetId, popoverHost, settingsBtn);
  });

  return box;
}

export function syncAgentTileComposer(
  panel: HTMLDivElement,
  sessionId: string,
  snapshot: AppServerControlHistorySnapshot | null,
  isTiled: boolean,
  onFocusTile: (sessionId: string) => void,
): void {
  ensureTiledComposerHooks();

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
    box = createAgentTileComposerBox(sessionId, onFocusTile);
    host.appendChild(box);
  }

  box.dataset.sessionId = sessionId;
  tileBoxes.set(sessionId, box);
  box.hidden = false;
  shell.hidden = false;

  const stopBtn = box.querySelector<HTMLButtonElement>('.agent-tile-composer-stop');
  const sendBtn = box.querySelector<HTMLButtonElement>('.agent-tile-composer-send');
  const metaLabel = box.querySelector<HTMLElement>('.agent-tile-composer-meta');
  const busy = isTurnBusy(snapshot);
  if (stopBtn) {
    stopBtn.hidden = !busy;
  }
  if (sendBtn) {
    sendBtn.disabled = tileSubmitting.has(sessionId);
  }
  if (metaLabel) {
    metaLabel.textContent = formatTileMeta(snapshot);
  }
  renderTileAttachments(sessionId);
}
