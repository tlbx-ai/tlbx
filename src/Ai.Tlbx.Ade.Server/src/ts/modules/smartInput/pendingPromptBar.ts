/**
 * Per-session prompt queue for host startup and turns without native steering.
 *
 * Prompts submitted while a turn is running stay safely queued as pending and
 * auto-dispatch once the current turn finishes, while offering an explicit
 * "Send now (cancels current)" action if the user intentionally wants to abort.
 */

import { SessionSendLock } from './inputGuards';
import type { AppServerControlComposerDraftAttachment } from './appServerControlAttachments';
import {
  APP_SERVER_CONTROL_QUICK_SETTINGS_CHANGED_EVENT,
  getAppServerControlStartupState,
  type AppServerControlQuickSettingsChangedEventDetail,
} from '../appServerControl/quickSettings';
import type { SmartInputComposerDraft } from './smartInputComposerDraft';
import {
  APP_SERVER_CONTROL_TURN_STATE_CHANGED_EVENT,
  handleAppServerControlEscape,
  hasInterruptibleAppServerControlTurnWork,
} from '../appServerControl/input';

export interface PendingComposerPrompt {
  id: string;
  text: string;
  draft: SmartInputComposerDraft;
  attachments: AppServerControlComposerDraftAttachment[];
}

export interface PendingPromptDispatchOptions {
  interruptActiveTurn: boolean;
}

export interface PendingPromptBarArgs {
  host: HTMLElement;
  activeSession: () => string | null;
  onDispatch: (
    sessionId: string,
    item: PendingComposerPrompt,
    options: PendingPromptDispatchOptions,
  ) => Promise<void>;
  onEdit?: (sessionId: string, item: PendingComposerPrompt) => void;
}

const CHANGED_EVENT = 'tlbx:pending-prompts-changed';
const queues = new Map<string, PendingComposerPrompt[]>();
const dispatchingSessions = new SessionSendLock();

export async function interruptBeforeDispatch(
  sessionId: string,
  item: PendingComposerPrompt,
  options: PendingPromptDispatchOptions,
): Promise<boolean> {
  if (!options.interruptActiveTurn || !hasInterruptibleAppServerControlTurnWork(sessionId))
    return true;
  if (await handleAppServerControlEscape(sessionId)) return true;
  queues.set(sessionId, [item, ...(queues.get(sessionId) ?? [])]);
  notifyChanged(sessionId);
  return false;
}

export function dispatchPendingPrompt(
  sessionId: string,
  dispatch: PendingPromptBarArgs['onDispatch'],
  promptId?: string,
): Promise<void> {
  return dispatchingSessions.run(sessionId, async () => {
    const item = promptId
      ? removePendingComposerPrompt(sessionId, promptId)
      : shiftPendingComposerPrompt(sessionId);
    if (item) await dispatch(sessionId, item, { interruptActiveTurn: Boolean(promptId) });
  });
}
let nextPendingId = 1;

function notifyChanged(sessionId: string): void {
  if (typeof window !== 'undefined' && typeof window.dispatchEvent === 'function') {
    window.dispatchEvent(new CustomEvent(CHANGED_EVENT, { detail: { sessionId } }));
  }
}

export function enqueuePendingComposerPrompt(
  sessionId: string,
  input: Omit<PendingComposerPrompt, 'id'>,
): PendingComposerPrompt {
  const item: PendingComposerPrompt = {
    id: `pending-${nextPendingId++}`,
    text: input.text,
    draft: input.draft,
    attachments: [...input.attachments],
  };
  const list = queues.get(sessionId) ?? [];
  list.push(item);
  queues.set(sessionId, list);
  notifyChanged(sessionId);
  return item;
}

export function getPendingComposerPrompts(sessionId: string | null): PendingComposerPrompt[] {
  if (!sessionId) return [];
  return [...(queues.get(sessionId) ?? [])];
}

export function removePendingComposerPrompt(
  sessionId: string,
  id: string,
): PendingComposerPrompt | null {
  const list = queues.get(sessionId);
  if (!list) return null;
  const idx = list.findIndex((item) => item.id === id);
  if (idx < 0) return null;
  const [removed] = list.splice(idx, 1);
  if (list.length === 0) queues.delete(sessionId);
  notifyChanged(sessionId);
  return removed ?? null;
}

export function shiftPendingComposerPrompt(sessionId: string): PendingComposerPrompt | null {
  const list = queues.get(sessionId);
  if (!list || list.length === 0) return null;
  const next = list.shift() ?? null;
  if (list.length === 0) queues.delete(sessionId);
  notifyChanged(sessionId);
  return next;
}

export function transferPendingComposerPrompts(from: string, to: string): void {
  const pending = queues.get(from);
  if (!pending || from === to) return;
  queues.delete(from);
  queues.set(to, [...pending, ...(queues.get(to) ?? [])]);
  notifyChanged(to);
}

export function clearPendingComposerPrompts(sessionId: string): void {
  if (queues.delete(sessionId)) notifyChanged(sessionId);
}

function summarizePrompt(item: PendingComposerPrompt): string {
  const singleLine = item.text.replace(/\s+/g, ' ').trim();
  if (singleLine) return singleLine;
  if (item.attachments.length === 1) return item.attachments[0]?.displayName || '1 attachment';
  return `${item.attachments.length} attachments`;
}

function createPromptRow(
  sessionId: string,
  item: PendingComposerPrompt,
  index: number,
  total: number,
  args: PendingPromptBarArgs,
): HTMLElement {
  const row = document.createElement('div');
  row.className = 'pending-prompt-item';
  row.dataset.pendingId = item.id;

  const badge = document.createElement('span');
  badge.className = 'pending-prompt-badge';
  const dot = document.createElement('span');
  dot.className = 'pending-prompt-dot';
  dot.setAttribute('aria-hidden', 'true');
  const badgeLabel = document.createElement('span');
  badgeLabel.textContent = total > 1 ? `Pending #${index + 1}` : 'Pending';
  badge.append(dot, badgeLabel);

  const preview = document.createElement('span');
  preview.className = 'pending-prompt-preview';
  const summary = summarizePrompt(item);
  preview.textContent = summary;
  preview.title = item.text || summary;

  const meta = document.createElement('span');
  meta.className = 'pending-prompt-meta';
  if (item.attachments.length > 0 && item.text.trim()) {
    meta.textContent = `+${item.attachments.length}`;
    meta.title = `${item.attachments.length} attachment(s)`;
  } else {
    meta.hidden = true;
  }

  const actions = document.createElement('div');
  actions.className = 'pending-prompt-actions';

  if (
    index === 0 &&
    getAppServerControlStartupState(sessionId) === 'ready' &&
    hasInterruptibleAppServerControlTurnWork(sessionId)
  ) {
    const sendNowBtn = document.createElement('button');
    sendNowBtn.type = 'button';
    sendNowBtn.className = 'agent-view-btn pending-prompt-send-now-btn';
    sendNowBtn.textContent = 'Send now (cancels current)';
    sendNowBtn.title = 'Interrupt the currently running task and send this prompt immediately';
    sendNowBtn.addEventListener('click', () => {
      void dispatchPendingPrompt(sessionId, args.onDispatch, item.id);
    });
    actions.append(sendNowBtn);
  }

  if (args.onEdit) {
    const editBtn = document.createElement('button');
    editBtn.type = 'button';
    editBtn.className = 'agent-view-btn pending-prompt-edit-btn';
    editBtn.textContent = 'Edit';
    editBtn.title = 'Move back into composer';
    editBtn.addEventListener('click', () => {
      const removed = removePendingComposerPrompt(sessionId, item.id);
      if (removed) args.onEdit?.(sessionId, removed);
    });
    actions.append(editBtn);
  }

  const removeBtn = document.createElement('button');
  removeBtn.type = 'button';
  removeBtn.className = 'agent-view-btn pending-prompt-remove-btn';
  removeBtn.textContent = '×';
  removeBtn.title = 'Discard pending prompt';
  removeBtn.setAttribute('aria-label', 'Discard pending prompt');
  removeBtn.addEventListener('click', () => {
    removePendingComposerPrompt(sessionId, item.id);
  });
  actions.append(removeBtn);

  row.append(badge, preview, meta, actions);
  return row;
}

export function initializePendingPromptBar(args: PendingPromptBarArgs): () => void {
  const bar = document.createElement('div');
  bar.className = 'smart-input-pending-prompt-bar';
  bar.hidden = true;
  bar.setAttribute('role', 'region');
  bar.setAttribute('aria-label', 'Pending prompts');
  args.host.prepend(bar);

  const sync = (): void => {
    const sid = args.activeSession();
    const items = getPendingComposerPrompts(sid);
    bar.hidden = !sid || items.length === 0;
    if (bar.hidden || !sid) {
      bar.replaceChildren();
      return;
    }
    const rows = items.map((item, idx) => createPromptRow(sid, item, idx, items.length, args));
    bar.replaceChildren(...rows);
  };

  const flushIfIdle = (sessionId: string): void => {
    if (!queues.has(sessionId)) return;
    if (getAppServerControlStartupState(sessionId) !== 'ready') return;
    if (hasInterruptibleAppServerControlTurnWork(sessionId)) return;
    void dispatchPendingPrompt(sessionId, args.onDispatch);
  };

  const onTurnStateChanged = (event: Event): void => {
    const detail = (event as CustomEvent<{ sessionId?: string; running?: boolean } | undefined>)
      .detail;
    if (detail?.sessionId && detail.running === false) {
      flushIfIdle(detail.sessionId);
    }
    sync();
  };

  window.addEventListener(APP_SERVER_CONTROL_QUICK_SETTINGS_CHANGED_EVENT, (event) => {
    const { sessionId, source } = (
      event as CustomEvent<AppServerControlQuickSettingsChangedEventDetail>
    ).detail;
    if (!queues.has(sessionId)) return;
    if (source === 'remove') {
      clearPendingComposerPrompts(sessionId);
      return;
    }
    // Let the history update finish binding the actual session and its turn before delivery.
    queueMicrotask(() => {
      flushIfIdle(sessionId);
      sync();
    });
  });
  window.addEventListener(CHANGED_EVENT, sync);
  window.addEventListener(APP_SERVER_CONTROL_TURN_STATE_CHANGED_EVENT, onTurnStateChanged);
  sync();
  return sync;
}
