import { requireNativeProviderConsent } from '../appServerControl/nativeAiConsent';
import { createSession as apiCreateSession, bootstrapWorker } from '../../api/client';
import type {
  CreateSessionRequest,
  LaunchEntry,
  WorkerBootstrapRequest,
  WorkerBootstrapResponse,
} from '../../api/types';
import { createPendingSession, clearPendingSession } from '../../pendingSession';
import { $stateWsConnected, setSession } from '../../stores';
import { showAlert } from '../../utils/dialog';
import { t } from '../i18n';
import { transferPendingComposerPrompts } from '../smartInput/pendingPromptBar';
import { closeSidebar } from '../sidebar';
import { runCloudSessionLaunch } from '../sidebar/cloudDeviceActions';
import { setSessionAppServerControlAvailability, switchTab } from '../sessionTabs';
import { openSessionLauncher, type SessionLauncherSelection } from '../sessionLauncher';
import { getSessionLaunchErrorMessage, showSessionLaunchFailure } from '../../sessionLaunchErrors';
import { transferAppServerControlQuickSettingsSession } from './quickSettings';
import { transferOptimisticAgentViewState } from '../agentView';
import {
  isAppServerControlHistoryEntry,
  normalizeHistoryAppServerControlProfile,
} from '../history/launchMode';
import {
  buildLauncherSessionRequest,
  buildWorkerLaunchPayload,
  failPendingAcpLaunch,
  runLocalTerminalSessionLaunch,
  runOptimisticAcpSessionLaunch,
} from './optimisticLaunch';
import type { Session } from '../../types';

async function createPeerSession(
  peerNodeId: string,
  request: CreateSessionRequest,
): Promise<{ data: Session | undefined; response: Response }> {
  const response = await fetch(
    `/api/connect/v3/peer-proxy/${encodeURIComponent(peerNodeId)}/api/sessions`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request),
    },
  );
  if (!response.ok) {
    throw new Error(
      (await response.text()) || `Remote session creation failed (${response.status})`,
    );
  }
  return { data: (await response.json()) as Session, response };
}

async function bootstrapPeerWorker(
  peerNodeId: string,
  request: WorkerBootstrapRequest,
): Promise<{ data: WorkerBootstrapResponse | undefined; response: Response }> {
  await requireNativeProviderConsent(request.profile);
  const response = await fetch(
    `/api/connect/v3/peer-proxy/${encodeURIComponent(peerNodeId)}/api/workers/bootstrap`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request),
    },
  );
  if (!response.ok) {
    throw new Error((await response.text()) || `Remote agent launch failed (${response.status})`);
  }
  return { data: (await response.json()) as WorkerBootstrapResponse, response };
}

export interface CreateSessionFlowDeps<TShell> {
  resolveNewSessionDimensions: () => Promise<{ cols: number; rows: number }>;
  waitForApiReachability: () => Promise<void>;
  resolveLauncherShell: () => TShell;
  toHubCompositeId: (machineId: string, sessionId: string) => string;
  newlyCreatedSessions: Set<string>;
  selectSession: (sessionId: string) => void;
  activateNewAppServerControlSession: (session: Session) => void;
  launchFromBookmark?: (entry: LaunchEntry) => void;
  logError: (message: () => string) => void;
}

function resolveRemotePeerTarget(target: SessionLauncherSelection['target']): {
  isRemote: boolean;
  peerNodeId: string | null;
  peerName: string | null;
} {
  if (target.kind !== 'hub') {
    return { isRemote: false, peerNodeId: null, peerName: null };
  }
  return { isRemote: true, peerNodeId: target.machineId, peerName: target.machineName };
}

function normalizeRemoteBookmarkSelection(
  selection: SessionLauncherSelection,
): SessionLauncherSelection {
  if (!selection.bookmarkEntry || !selection.bookmarkPeerNodeId) {
    return selection;
  }
  const entry = selection.bookmarkEntry;
  const isBookmarkAcp = isAppServerControlHistoryEntry(entry);
  const profile = normalizeHistoryAppServerControlProfile(entry.profile);
  return {
    provider: isBookmarkAcp && profile ? profile : 'terminal',
    launchMode: 'new',
    surfaceMode: isBookmarkAcp ? 'acp' : 'tui',
    tuiCommand: !isBookmarkAcp ? entry.commandLine?.trim() || null : null,
    workingDirectory: entry.workingDirectory.trim() || null,
    target: {
      id: `peer:${selection.bookmarkPeerNodeId}`,
      kind: 'hub',
      machineId: selection.bookmarkPeerNodeId,
      machineName: selection.bookmarkPeerName ?? selection.bookmarkPeerNodeId,
      baseUrl: '',
      currentVersion: null,
    },
  };
}

export async function runCreateSessionFlow<TShell>(
  deps: CreateSessionFlowDeps<TShell>,
  preset?: string,
  peerId?: string,
): Promise<void> {
  let selection: SessionLauncherSelection | null;
  try {
    selection = await openSessionLauncher(preset, peerId);
  } catch (error) {
    void showAlert(getSessionLaunchErrorMessage(error), { title: t('sessionLauncher.loadFailed') });
    return;
  }
  if (!selection) return;

  if (selection.cloudLaunch) {
    closeSidebar();
    void runCloudSessionLaunch(selection.cloudLaunch.device, 'create', {
      prompt: selection.cloudLaunch.prompt,
      environmentId: selection.cloudLaunch.environmentId,
      workingDirectory: selection.workingDirectory,
    });
    return;
  }

  if (selection.bookmarkEntry && !selection.bookmarkPeerNodeId && deps.launchFromBookmark) {
    closeSidebar();
    deps.launchFromBookmark(selection.bookmarkEntry);
    return;
  }

  const effectiveSelection = normalizeRemoteBookmarkSelection(selection);

  let dimensions: { cols: number; rows: number };
  try {
    const reachability = $stateWsConnected.get()
      ? Promise.resolve()
      : deps.waitForApiReachability();
    [dimensions] = await Promise.all([deps.resolveNewSessionDimensions(), reachability]);
  } catch (error: unknown) {
    showSessionLaunchFailure(error);
    return;
  }

  const { cols, rows } = dimensions;
  const {
    isRemote: isRemotePeer,
    peerNodeId: remotePeerNodeId,
    peerName: remotePeerName,
  } = resolveRemotePeerTarget(effectiveSelection.target);
  const isAcpLaunch =
    effectiveSelection.provider !== 'terminal' && effectiveSelection.surfaceMode !== 'tui';
  const tempId = createPendingSession(cols, rows, {
    appServerControlOnly: isAcpLaunch,
    profileHint: isAcpLaunch ? effectiveSelection.provider : null,
    currentDirectory: effectiveSelection.workingDirectory,
    originPeerName: remotePeerName,
    originPeerNodeId: remotePeerNodeId,
  });
  const req = buildLauncherSessionRequest(
    cols,
    rows,
    (isRemotePeer ? undefined : deps.resolveLauncherShell()) as never,
    effectiveSelection.workingDirectory,
    effectiveSelection.tuiCommand,
  );
  closeSidebar();

  const fail = (label: string, e: unknown): void => {
    failPendingAcpLaunch(tempId, e);
    clearPendingSession(tempId);
    deps.logError(() => `${label}: ${String(e)}`);
    showSessionLaunchFailure(e);
  };
  if (!isAcpLaunch) {
    runLocalTerminalSessionLaunch({
      tempId,
      startLocal: () =>
        remotePeerNodeId ? createPeerSession(remotePeerNodeId, req) : apiCreateSession(req),
      clearPending: clearPendingSession,
      onSuccess: (data) => {
        setSession(data);
        deps.newlyCreatedSessions.add(data.id);
        deps.selectSession(data.id);
      },
      onError: (e) => {
        fail(remotePeerNodeId ? 'Failed to create remote session' : 'Failed to create session', e);
      },
    });
    return;
  }

  const workerPayload = buildWorkerLaunchPayload(
    req,
    effectiveSelection.provider,
    effectiveSelection.resumeThreadId,
    effectiveSelection.agent,
  );
  runOptimisticAcpSessionLaunch({
    tempId,
    startBootstrap: () =>
      remotePeerNodeId
        ? bootstrapPeerWorker(remotePeerNodeId, workerPayload)
        : bootstrapWorker(workerPayload),
    openPending: (id) => {
      setSessionAppServerControlAvailability(id, true);
      deps.selectSession(id);
      switchTab(id, 'agent');
    },
    transferState: (from, to) => {
      transferPendingComposerPrompts(from, to);
      transferAppServerControlQuickSettingsSession(from, to);
      transferOptimisticAgentViewState(from, to);
    },
    clearPending: clearPendingSession,
    activateReal: deps.activateNewAppServerControlSession,
    onError: (e) => {
      fail(
        remotePeerNodeId
          ? 'Failed to create remote worker session'
          : 'Failed to create worker session',
        e,
      );
    },
  });
}
