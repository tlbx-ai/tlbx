import { createRemoteSession, refreshHubState } from '../hub';
import { createSession as apiCreateSession, bootstrapWorker } from '../../api/client';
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
  runHubTerminalSessionLaunch,
  runLocalTerminalSessionLaunch,
  runOptimisticAcpSessionLaunch,
} from './optimisticLaunch';
import type { Session } from '../../types';

export interface CreateSessionFlowDeps<TShell> {
  resolveNewSessionDimensions: () => Promise<{ cols: number; rows: number }>;
  waitForApiReachability: () => Promise<void>;
  resolveLauncherShell: () => TShell;
  toHubCompositeId: (machineId: string, sessionId: string) => string;
  newlyCreatedSessions: Set<string>;
  selectSession: (sessionId: string) => void;
  activateNewAppServerControlSession: (session: Session) => void;
  logError: (message: () => string) => void;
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
  const isAcpLaunch =
    selection.target.kind !== 'hub' &&
    selection.provider !== 'terminal' &&
    selection.surfaceMode !== 'tui';
  const tempId = createPendingSession(
    cols,
    rows,
    isAcpLaunch
      ? {
          appServerControlOnly: true,
          profileHint: selection.provider,
          currentDirectory: selection.workingDirectory,
        }
      : {},
  );
  const req = buildLauncherSessionRequest(
    cols,
    rows,
    deps.resolveLauncherShell() as never,
    selection.workingDirectory,
    selection.tuiCommand,
  );
  closeSidebar();

  if (selection.target.kind === 'hub') {
    const { machineId } = selection.target;
    const title = t('sessionLauncher.createFailed');
    runHubTerminalSessionLaunch({
      tempId,
      machineId,
      provider: selection.provider,
      title,
      remoteTerminalOnlyMessage: t('sessionLauncher.remoteTerminalOnly'),
      startRemote: () => createRemoteSession(machineId, req),
      refreshHub: refreshHubState,
      clearPending: clearPendingSession,
      onSuccess: (mId, sId) => {
        const compositeId = deps.toHubCompositeId(mId, sId);
        deps.newlyCreatedSessions.add(compositeId);
        deps.selectSession(compositeId);
      },
      onError: (e) => {
        deps.logError(() => `Failed to create remote session: ${String(e)}`);
        void showAlert(getSessionLaunchErrorMessage(e), { title });
      },
      onInvalidProvider: (msg, alertTitle) => {
        void showAlert(msg, { title: alertTitle });
      },
    });
    return;
  }

  const fail = (label: string, e: unknown): void => {
    failPendingAcpLaunch(tempId, e);
    clearPendingSession(tempId);
    deps.logError(() => `${label}: ${String(e)}`);
    showSessionLaunchFailure(e);
  };
  if (!isAcpLaunch) {
    runLocalTerminalSessionLaunch({
      tempId,
      startLocal: () => apiCreateSession(req),
      clearPending: clearPendingSession,
      onSuccess: (data) => {
        setSession(data);
        deps.newlyCreatedSessions.add(data.id);
        deps.selectSession(data.id);
      },
      onError: (e) => {
        fail('Failed to create session', e);
      },
    });
    return;
  }

  runOptimisticAcpSessionLaunch({
    tempId,
    startBootstrap: () =>
      bootstrapWorker(buildWorkerLaunchPayload(req, selection.provider, selection.resumeThreadId)),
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
      fail('Failed to create worker session', e);
    },
  });
}
