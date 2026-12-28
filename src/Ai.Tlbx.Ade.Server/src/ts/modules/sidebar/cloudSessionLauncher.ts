import { bootstrapWorker, createSession as apiCreateSession } from '../../api/client';
import type { ShellType } from '../../api/types';
import { clearPendingSession, createPendingSession } from '../../pendingSession';
import { showSessionLaunchFailure } from '../../sessionLaunchErrors';
import { $currentSettings, setSession } from '../../stores';
import type { Session } from '../../types';
import { transferOptimisticAgentViewState } from '../agentView';
import {
  failPendingAcpLaunch,
  runOptimisticAcpSessionLaunch,
} from '../appServerControl/optimisticLaunch';
import { transferAppServerControlQuickSettingsSession } from '../appServerControl/quickSettings';
import { setSessionAppServerControlAvailability, switchTab } from '../sessionTabs';
import { transferPendingComposerPrompts } from '../smartInput/pendingPromptBar';
import type {
  CloudChatSessionOpenEventDetail,
  CloudSessionLaunchEventDetail,
} from './cloudDeviceActions';
import { linkLocalSessionToCloudSession, refreshSidebarCloudDevices } from './cloudDevicesState';

export interface CloudSessionLauncherDeps {
  resolveNewSessionDimensions: () => Promise<{ cols: number; rows: number }>;
  waitForApiReachability: () => Promise<void>;
  resolveLauncherShell: () => ShellType | null;
  closeSidebar: () => void;
  newlyCreatedSessions: Set<string>;
  selectSession: (sessionId: string, options?: { userInitiated?: boolean }) => void;
  activateNewAppServerControlSession: (session: Session) => void;
  logError: (message: () => string) => void;
}

export async function launchCloudTerminalSession(
  deps: CloudSessionLauncherDeps,
  detail: CloudSessionLaunchEventDetail,
): Promise<void> {
  const { launch } = detail;
  let dimensions: { cols: number; rows: number };
  try {
    [dimensions] = await Promise.all([
      deps.resolveNewSessionDimensions(),
      deps.waitForApiReachability(),
    ]);
  } catch (error: unknown) {
    showSessionLaunchFailure(error);
    return;
  }

  deps.closeSidebar();
  try {
    const cwd = launch.workingDirectory?.trim();
    const { data, response } = await apiCreateSession({
      cols: dimensions.cols,
      rows: dimensions.rows,
      shell: deps.resolveLauncherShell(),
      ...(cwd ? { workingDirectory: cwd } : {}),
      name: launch.name,
      topic: launch.topic,
      launchCommand: launch.launchCommand,
    });
    if (!response.ok || !data) {
      throw new Error(`Failed to create cloud terminal session (HTTP ${String(response.status)})`);
    }
    setSession(data);
    deps.newlyCreatedSessions.add(data.id);
    deps.selectSession(data.id, { userInitiated: true });
    await linkLocalSessionToCloudSession(launch.session.id, data.id);
    void refreshSidebarCloudDevices();
  } catch (error: unknown) {
    deps.logError(() => `Failed to launch cloud session: ${String(error)}`);
    showSessionLaunchFailure(error);
  }
}

export async function openCloudChatSession(
  deps: CloudSessionLauncherDeps,
  detail: CloudChatSessionOpenEventDetail,
): Promise<void> {
  const { device, session } = detail;
  const profile = device.agentChatProfile?.trim();
  if (!profile) return;

  let dimensions: { cols: number; rows: number };
  try {
    [dimensions] = await Promise.all([
      deps.resolveNewSessionDimensions(),
      deps.waitForApiReachability(),
    ]);
  } catch (error: unknown) {
    showSessionLaunchFailure(error);
    return;
  }

  deps.closeSidebar();
  const workingDirectory = $currentSettings.get()?.defaultWorkingDirectory.trim() || null;
  const title = session.title.trim();
  const tempId = createPendingSession(dimensions.cols, dimensions.rows, {
    appServerControlOnly: true,
    profileHint: profile,
    name: title || device.name,
    currentDirectory: workingDirectory,
  });

  runOptimisticAcpSessionLaunch({
    tempId,
    startBootstrap: () =>
      bootstrapWorker({
        cols: dimensions.cols,
        rows: dimensions.rows,
        shell: deps.resolveLauncherShell(),
        workingDirectory,
        agentControlled: false,
        injectGuidance: false,
        profile,
        resumeThreadId: session.externalId?.trim() || null,
        ...(session.environmentId?.trim() ? { agent: session.environmentId.trim() } : {}),
        ...(title ? { name: title } : {}),
        appServerControlOnly: true,
        launchDelayMs: 0,
        slashCommands: [],
        slashCommandDelayMs: 350,
      }),
    openPending: (id) => {
      setSessionAppServerControlAvailability(id, true);
      deps.selectSession(id, { userInitiated: true });
      switchTab(id, 'agent');
    },
    transferState: (from, to) => {
      transferPendingComposerPrompts(from, to);
      transferAppServerControlQuickSettingsSession(from, to);
      transferOptimisticAgentViewState(from, to);
    },
    clearPending: clearPendingSession,
    activateReal: (realSession) => {
      deps.activateNewAppServerControlSession(realSession);
      if (session.source === 'tracked') {
        void linkLocalSessionToCloudSession(session.id, realSession.id);
      }
    },
    onError: (error) => {
      failPendingAcpLaunch(tempId, error);
      clearPendingSession(tempId);
      deps.logError(() => `Failed to open cloud chat session: ${String(error)}`);
      showSessionLaunchFailure(error);
    },
  });
}
