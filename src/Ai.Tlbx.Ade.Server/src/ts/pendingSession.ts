import { pendingSessions } from './state';
import { removeSession, setSession } from './stores';
import type { Session } from './types';

export interface PendingSessionDetails {
  name?: string | null;
  currentDirectory?: string | null;
  shellType?: string | null;
  bookmarkId?: string | null;
  appServerControlOnly?: boolean;
  profileHint?: string | null;
  originPeerName?: string | null;
  originPeerNodeId?: string | null;
  originPeerPlatform?: string | null;
}

export function createPendingSession(
  cols: number,
  rows: number,
  details: PendingSessionDetails = {},
): string {
  const tempId = 'pending-' + crypto.randomUUID();
  const tempSession: Session = {
    id: tempId,
    pid: 0,
    createdAt: new Date().toISOString(),
    isRunning: false,
    exitCode: null,
    name: details.name?.trim() || '',
    terminalTitle: '',
    topic: null,
    currentDirectory: details.currentDirectory?.trim() || '',
    foregroundPid: null,
    foregroundName: null,
    foregroundCommandLine: null,
    foregroundDisplayName: null,
    foregroundProcessIdentity: null,
    shellType: details.shellType?.trim() || 'Loading...',
    cols,
    rows,
    manuallyNamed: false,
    supervisor: {
      state: 'unknown',
      profile: 'unknown',
      needsAttention: false,
      attentionReason: null,
      attentionScore: 0,
      lastInputAt: null,
      lastOutputAt: null,
      lastBellAt: null,
      currentHeat: 0,
      lastTextOutputAt: null,
      textActivityAgeMs: null,
      programState: null,
      programKind: null,
      programApp: null,
      programMessage: null,
      programProgress: null,
    },
    order: Date.now(),
    parentSessionId: null,
    bookmarkId: details.bookmarkId ?? null,
    spaceId: null,
    workspacePath: null,
    surface: null,
    isAdHoc: true,
    agentControlled: false,
    appServerControlOnly: details.appServerControlOnly === true,
    isBackground: false,
    backgroundTask: null,
    backgroundState: null,
    backgroundSummary: null,
    backgroundQuestion: null,
    profileHint: details.profileHint ?? null,
    appServerControlResumeThreadId: null,
    hasAppServerControlHistory: false,
    agentAttachPoint: null,
    originPeerName: details.originPeerName ?? null,
    originPeerNodeId: details.originPeerNodeId ?? null,
    originPeerPlatform: details.originPeerPlatform ?? null,
  };

  // Store subscribers may open the Agent pane synchronously. Mark it first.
  pendingSessions.add(tempId);
  setSession(tempSession);
  return tempId;
}

export function clearPendingSession(tempId: string): void {
  // Keep the marker through synchronous removal notifications.
  removeSession(tempId);
  pendingSessions.delete(tempId);
}
