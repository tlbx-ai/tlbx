import { getOrCreateTabId } from '../../utils/cookies';
import {
  toPersistedAppServerControlComposerDraftAttachment,
  type AppServerControlComposerDraftAttachment,
  type PersistedAppServerControlComposerDraftAttachment,
} from './appServerControlAttachments';
import type { SmartInputComposerDraft } from './smartInputComposerDraft';

export interface SyncedPromptDraft {
  sessionId: string;
  revision: number;
  sourceClientId: string;
  updatedAtUtc: string;
  composerDraftJson: string | null;
  attachments: PersistedAppServerControlComposerDraftAttachment[];
}

type RemotePromptDraftListener = (draft: SyncedPromptDraft) => void;

const DRAFT_SYNC_DEBOUNCE_MS = 250;

const lastKnownRevisions = new Map<string, number>();
const pendingTimers = new Map<string, ReturnType<typeof setTimeout>>();
const pendingSnapshots = new Map<string, SyncedPromptDraft>();
const lastSentFingerprints = new Map<string, { fingerprint: string }>();
let remoteListener: RemotePromptDraftListener | null = null;

function getClientId(): string {
  try {
    return getOrCreateTabId();
  } catch {
    return 'unknown-client';
  }
}

function serializeComposerDraft(draft: SmartInputComposerDraft | null): string | null {
  if (!draft) return null;
  const hasContent =
    Boolean(draft.richDoc) ||
    draft.parts.length > 0 ||
    Object.keys(draft.nextOrdinalByKind).length > 0;
  return hasContent ? JSON.stringify(draft) : null;
}

function serializeAttachments(
  attachments: readonly AppServerControlComposerDraftAttachment[],
): PersistedAppServerControlComposerDraftAttachment[] {
  const result: PersistedAppServerControlComposerDraftAttachment[] = [];
  for (const attachment of attachments) {
    const persisted = toPersistedAppServerControlComposerDraftAttachment(attachment);
    if (persisted) {
      result.push(persisted);
    }
  }
  return result;
}

async function pushDraftToServer(
  sessionId: string,
  composerDraftJson: string | null,
  attachments: PersistedAppServerControlComposerDraftAttachment[],
): Promise<void> {
  const sourceClientId = getClientId();
  const isEmpty = composerDraftJson === null && attachments.length === 0;
  const fingerprint = isEmpty ? '' : `${composerDraftJson ?? ''}\0${JSON.stringify(attachments)}`;
  if (lastSentFingerprints.get(sessionId)?.fingerprint === fingerprint) {
    return;
  }
  const attempt = { fingerprint };
  lastSentFingerprints.set(sessionId, attempt);
  let savedSuccessfully = false;

  try {
    const url = isEmpty
      ? `/api/sessions/${encodeURIComponent(sessionId)}/draft?sourceClientId=${encodeURIComponent(sourceClientId)}`
      : `/api/sessions/${encodeURIComponent(sessionId)}/draft`;
    const init: RequestInit = isEmpty
      ? { method: 'DELETE', credentials: 'same-origin' }
      : {
          method: 'PUT',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            sourceClientId,
            composerDraftJson,
            attachments,
          }),
        };
    const res = await fetch(url, init);
    if (!res.ok) return;
    savedSuccessfully = true;
    const saved = (await res.json()) as SyncedPromptDraft;
    if (typeof saved.revision === 'number') {
      const prev = lastKnownRevisions.get(sessionId) ?? 0;
      if (saved.revision > prev) {
        lastKnownRevisions.set(sessionId, saved.revision);
      }
    }
  } catch {
    // A later edit can retry this draft.
  } finally {
    if (!savedSuccessfully && lastSentFingerprints.get(sessionId) === attempt)
      lastSentFingerprints.delete(sessionId);
  }
}

export function schedulePromptDraftSync(
  sessionId: string,
  draft: SmartInputComposerDraft | null,
  attachments: readonly AppServerControlComposerDraftAttachment[],
  immediate = false,
): void {
  if (!sessionId) return;
  const existingTimer = pendingTimers.get(sessionId);
  if (existingTimer !== undefined) {
    clearTimeout(existingTimer);
    pendingTimers.delete(sessionId);
  }

  const composerDraftJson = serializeComposerDraft(draft);
  const persistedAttachments = serializeAttachments(attachments);

  if (immediate) {
    void pushDraftToServer(sessionId, composerDraftJson, persistedAttachments);
    return;
  }

  const timer = setTimeout(() => {
    pendingTimers.delete(sessionId);
    void pushDraftToServer(sessionId, composerDraftJson, persistedAttachments);
  }, DRAFT_SYNC_DEBOUNCE_MS);
  pendingTimers.set(sessionId, timer);
}

export function forgetPromptDraftSyncSession(sessionId: string): void {
  const timer = pendingTimers.get(sessionId);
  if (timer !== undefined) {
    clearTimeout(timer);
    pendingTimers.delete(sessionId);
  }
  lastKnownRevisions.delete(sessionId);
  pendingSnapshots.delete(sessionId);
  lastSentFingerprints.delete(sessionId);
}

export function registerRemotePromptDraftListener(listener: RemotePromptDraftListener): void {
  remoteListener = listener;
  if (pendingSnapshots.size > 0) {
    const queued = Array.from(pendingSnapshots.values());
    pendingSnapshots.clear();
    for (const draft of queued) {
      listener(draft);
    }
  }
}

export interface PromptDraftSnapshotWsMessage {
  type: 'prompt-drafts-snapshot';
  drafts: SyncedPromptDraft[];
}

export interface PromptDraftUpdatedWsMessage {
  type: 'prompt-draft-updated';
  draft: SyncedPromptDraft;
}

export type PromptDraftWsMessage = PromptDraftSnapshotWsMessage | PromptDraftUpdatedWsMessage;

export function handlePromptDraftWsMessage(data: PromptDraftWsMessage): void {
  if (data.type === 'prompt-drafts-snapshot') {
    handleIncomingPromptDraftSnapshot(data.drafts);
  } else {
    handleIncomingPromptDraftUpdate(data.draft);
  }
}

export function handleIncomingPromptDraftSnapshot(drafts: readonly SyncedPromptDraft[]): void {
  for (const draft of drafts) {
    handleIncomingPromptDraftUpdate(draft);
  }
}

export function handleIncomingPromptDraftUpdate(draft: SyncedPromptDraft): void {
  if (!draft.sessionId) return;
  const prevRev = lastKnownRevisions.get(draft.sessionId) ?? 0;
  if (draft.revision <= prevRev) {
    return;
  }
  lastKnownRevisions.set(draft.sessionId, draft.revision);

  if (draft.sourceClientId && draft.sourceClientId === getClientId()) {
    return;
  }

  const isEmpty = !draft.composerDraftJson && draft.attachments.length === 0;
  const fingerprint = isEmpty
    ? ''
    : `${draft.composerDraftJson ?? ''}\0${JSON.stringify(draft.attachments)}`;
  clearTimeout(pendingTimers.get(draft.sessionId));
  pendingTimers.delete(draft.sessionId);
  lastSentFingerprints.set(draft.sessionId, { fingerprint });

  if (!remoteListener) {
    pendingSnapshots.set(draft.sessionId, draft);
    return;
  }
  remoteListener(draft);
}
