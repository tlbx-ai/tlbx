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
import { closeSidebar } from '../sidebar';
import { setSessionAppServerControlAvailability, switchTab } from '../sessionTabs';
import { openSessionLauncher, type SessionLauncherSelection } from '../sessionLauncher';
import { getSessionLaunchErrorMessage, showSessionLaunchFailure } from '../../sessionLaunchErrors';
import { transferAppServerControlQuickSettingsSession } from './quickSettings';
import { transferOptimisticAgentViewState } from '../agentView';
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

export async function runCreateSessionFlow<TShell>(
  deps: CreateSessionFlowDeps<TShell>,
): Promise<void> {
  let selection: SessionLauncherSelection | null;
  try {
    selection = await openSessionLauncher();
  } catch (error) {
    void showAlert(getSessionLaunchErrorMessage(error), { title: t('sessionLauncher.loadFailed') });
    return;
  }
  if (!selection) return;

  if (selection.bookmarkEntry && deps.launchFromBookmark) {
    closeSidebar();
    deps.launchFromBookmark(selection.bookmarkEntry);
    return;
  }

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
  } = resolveRemotePeerTarget(selection.target);
  const isAcpLaunch = selection.provider !== 'terminal' && selection.surfaceMode !== 'tui';
  const tempId = createPendingSession(cols, rows, {
    appServerControlOnly: isAcpLaunch,
    profileHint: isAcpLaunch ? selection.provider : null,
    currentDirectory: selection.workingDirectory,
    originPeerName: remotePeerName,
    originPeerNodeId: remotePeerNodeId,
  });
  const req = buildLauncherSessionRequest(
    cols,
    rows,
    (isRemotePeer ? undefined : deps.resolveLauncherShell()) as never,
    selection.workingDirectory,
    selection.tuiCommand,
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

  const workerPayload = buildWorkerLaunchPayload(req, selection.provider, selection.resumeThreadId);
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
