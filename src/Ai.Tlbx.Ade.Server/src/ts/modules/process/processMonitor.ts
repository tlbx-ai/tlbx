/**
 * Process Monitor Module
 *
 * Manages foreground process state for terminal sessions.
 * Tracks the direct child process for UI display (sidebar).
 */

import type { ProcessState, ForegroundChangePayload } from '../../types';
import { createLogger } from '../logging';

const log = createLogger('process');

const processStates = new Map<string, ProcessState>();

const processStateListeners = new Set<(sessionId: string, state: ProcessState) => void>();

/**
 * Add a listener for process state changes.
 */
export function addProcessStateListener(
  callback: (sessionId: string, state: ProcessState) => void,
): () => void {
  processStateListeners.add(callback);
  return () => {
    processStateListeners.delete(callback);
  };
}

/**
 * Get or create process state for a session.
 */
export function getProcessState(sessionId: string): ProcessState {
  let state = processStates.get(sessionId);
  if (!state) {
    state = {
      foregroundPid: null,
      foregroundName: null,
      foregroundCommandLine: null,
      foregroundCwd: null,
      foregroundDisplayName: null,
      foregroundProcessIdentity: null,
    };
    processStates.set(sessionId, state);
  }
  return state;
}

/**
 * Remove tracked foreground process state when a session closes.
 */
export function removeProcessMonitorState(sessionId: string): void {
  processStates.delete(sessionId);
}

/**
 * Handle foreground process change from server.
 */
export function handleForegroundChange(sessionId: string, payload: ForegroundChangePayload): void {
  const state = getProcessState(sessionId);

  state.foregroundPid = payload.Pid;
  state.foregroundName = payload.Name;
  state.foregroundCommandLine = payload.CommandLine ?? null;
  state.foregroundCwd = payload.Cwd ?? null;
  state.foregroundDisplayName = payload.DisplayName ?? null;
  state.foregroundProcessIdentity = payload.ProcessIdentity ?? null;

  notifyStateChange(sessionId, state);

  log.verbose(
    () =>
      `Foreground: ${payload.Name} (${payload.Pid}) cmd=${payload.CommandLine} in ${payload.Cwd}`,
  );
}

/**
 * Initialize process state from session data (e.g., on reconnect).
 * Only updates if the session has foreground process info.
 */
export function initializeFromSession(
  sessionId: string,
  foregroundPid: number | null,
  foregroundName: string | null,
  foregroundCommandLine: string | null,
  currentDirectory: string | null,
  foregroundDisplayName: string | null | undefined,
  foregroundProcessIdentity: string | null | undefined,
): void {
  if (!foregroundPid && !foregroundName && !currentDirectory) return;

  const state = getProcessState(sessionId);
  const changed =
    state.foregroundPid !== foregroundPid ||
    state.foregroundName !== foregroundName ||
    state.foregroundCommandLine !== foregroundCommandLine ||
    state.foregroundCwd !== currentDirectory ||
    state.foregroundDisplayName !== (foregroundDisplayName ?? null) ||
    state.foregroundProcessIdentity !== (foregroundProcessIdentity ?? null);

  if (changed) {
    state.foregroundPid = foregroundPid;
    state.foregroundName = foregroundName;
    state.foregroundCommandLine = foregroundCommandLine;
    state.foregroundCwd = currentDirectory;
    state.foregroundDisplayName = foregroundDisplayName ?? null;
    state.foregroundProcessIdentity = foregroundProcessIdentity ?? null;
    notifyStateChange(sessionId, state);
    log.verbose(() => `Initialized from session: ${foregroundName} in ${currentDirectory}`);
  }
}

/**
 * Get foreground process display info.
 */
export function getForegroundInfo(sessionId: string): {
  name: string | null;
  commandLine: string | null;
  cwd: string | null;
  displayName: string | null;
  processIdentity: string | null;
} {
  const state = processStates.get(sessionId);
  return {
    name: state?.foregroundName ?? null,
    commandLine: state?.foregroundCommandLine ?? null,
    cwd: state?.foregroundCwd ?? null,
    displayName: state?.foregroundDisplayName ?? null,
    processIdentity: state?.foregroundProcessIdentity ?? null,
  };
}

/**
 * Handle OSC-7 CWD update from shell prompt.
 */
export function handleOsc7Cwd(sessionId: string, cwd: string): void {
  const state = getProcessState(sessionId);
  if (state.foregroundCwd === cwd) return;
  state.foregroundCwd = cwd;
  notifyStateChange(sessionId, state);
  log.verbose(() => `OSC-7 CWD: ${cwd}`);
}

function notifyStateChange(sessionId: string, state: ProcessState): void {
  for (const listener of processStateListeners) {
    listener(sessionId, state);
  }
}
