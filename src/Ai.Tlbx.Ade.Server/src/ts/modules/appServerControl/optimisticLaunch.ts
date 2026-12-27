interface OptimisticAcpLaunchRecord {
  tempId: string;
  realSessionId: string | null;
  settled: boolean;
  promise: Promise<string>;
  resolve: (sessionId: string) => void;
  reject: (error: Error) => void;
}

const launchesByKey = new Map<string, OptimisticAcpLaunchRecord>();

export function buildLauncherSessionRequest<TShell>(
  cols: number,
  rows: number,
  shell: TShell,
  workingDirectory: string | null | undefined,
  tuiCommand: string | null | undefined,
): {
  cols: number;
  rows: number;
  shell: TShell;
  workingDirectory?: string;
  launchCommand?: string;
} {
  const cwd = workingDirectory?.trim();
  const cmd = tuiCommand?.trim();
  return {
    cols,
    rows,
    shell,
    ...(cwd ? { workingDirectory: cwd } : {}),
    ...(cmd ? { launchCommand: cmd } : {}),
  };
}

export function buildWorkerLaunchPayload<TShell>(
  base: {
    cols: number;
    rows: number;
    shell: TShell;
    workingDirectory?: string;
    launchCommand?: string;
  },
  profile: string,
  resumeThreadId: string | null | undefined,
  agent?: string | null,
) {
  const cleanAgent = agent?.trim();
  return {
    ...base,
    agentControlled: false,
    injectGuidance: profile !== 'claude-cloud',
    profile,
    resumeThreadId: resumeThreadId ?? null,
    ...(cleanAgent ? { agent: cleanAgent } : {}),
    appServerControlOnly: true,
    launchDelayMs: 0,
    slashCommands: [] as string[],
    slashCommandDelayMs: 350,
  };
}

/**
 * Registers an optimistic ACP launch for a newly created pending session so the user
 * can type and submit their first message immediately while session creation and
 * runtime attach complete in the background.
 */
export function registerPendingAcpLaunch(tempId: string): void {
  let resolve!: (sessionId: string) => void;
  let reject!: (error: Error) => void;
  const promise = new Promise<string>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  // Prevent unhandled rejection noise if no turn was queued before a launch failure.
  promise.catch(() => {});

  launchesByKey.set(tempId, {
    tempId,
    realSessionId: null,
    settled: false,
    promise,
    resolve,
    reject,
  });
}

export function bindPendingAcpLaunch(
  tempId: string,
  realSessionId: string,
  onTransfer?: (fromId: string, toId: string) => void,
): void {
  const record = launchesByKey.get(tempId);
  if (record && !record.settled) {
    record.realSessionId = realSessionId;
    launchesByKey.set(realSessionId, record);
  }
  onTransfer?.(tempId, realSessionId);
}

export function markAcpSessionReady(sessionId: string): void {
  const record = launchesByKey.get(sessionId);
  if (!record || record.settled) return;
  record.settled = true;
  launchesByKey.delete(record.tempId);
  if (record.realSessionId) {
    launchesByKey.delete(record.realSessionId);
  }
  launchesByKey.delete(sessionId);
  record.resolve(sessionId);
}

export function failPendingAcpLaunch(sessionIdOrTempId: string, error: unknown): void {
  const record = launchesByKey.get(sessionIdOrTempId);
  if (!record || record.settled) return;
  record.settled = true;
  launchesByKey.delete(record.tempId);
  if (record.realSessionId) {
    launchesByKey.delete(record.realSessionId);
  }
  launchesByKey.delete(sessionIdOrTempId);
  record.reject(error instanceof Error ? error : new Error(String(error)));
}

export function isPendingOrAttachingAcpSession(sessionId: string): boolean {
  const record = launchesByKey.get(sessionId);
  return Boolean(record && !record.settled);
}

export function resolveLiveAcpSessionId(sessionId: string): string {
  const record = launchesByKey.get(sessionId);
  return record?.realSessionId ?? sessionId;
}

export async function waitForAcpSessionReady(sessionId: string): Promise<string> {
  const record = launchesByKey.get(sessionId);
  if (!record) return sessionId;
  return record.promise;
}

export function runOptimisticAcpSessionLaunch<TSession extends { id: string }>(options: {
  tempId: string;
  startBootstrap: () => Promise<{
    data?: { session?: TSession | null | undefined } | null | undefined;
  }>;
  openPending: (tempId: string) => void;
  transferState: (fromId: string, toId: string) => void;
  clearPending: (tempId: string) => void;
  activateReal: (session: TSession) => void;
  onError: (error: unknown) => void;
}): void {
  const {
    tempId,
    startBootstrap,
    openPending,
    transferState,
    clearPending,
    activateReal,
    onError,
  } = options;
  registerPendingAcpLaunch(tempId);
  openPending(tempId);
  startBootstrap()
    .then(({ data }) => {
      const session = data?.session;
      if (!session) {
        failPendingAcpLaunch(tempId, new Error('Session creation returned no session.'));
        clearPending(tempId);
        return;
      }
      bindPendingAcpLaunch(tempId, session.id, transferState);
      clearPending(tempId);
      activateReal(session);
    })
    .catch((e: unknown) => {
      onError(e);
    });
}

export function runHubTerminalSessionLaunch<TSession extends { id: string }>(options: {
  tempId: string;
  machineId: string;
  provider: string;
  title: string;
  remoteTerminalOnlyMessage: string;
  startRemote: () => Promise<TSession>;
  refreshHub: () => Promise<void>;
  clearPending: (id: string) => void;
  onSuccess: (machineId: string, sessionId: string) => void;
  onError: (error: unknown) => void;
  onInvalidProvider: (message: string, title: string) => void;
}): void {
  if (options.provider !== 'terminal') {
    options.clearPending(options.tempId);
    options.onInvalidProvider(options.remoteTerminalOnlyMessage, options.title);
    return;
  }
  options
    .startRemote()
    .then(async (session) => {
      await options.refreshHub();
      options.clearPending(options.tempId);
      options.onSuccess(options.machineId, session.id);
    })
    .catch((e: unknown) => {
      options.clearPending(options.tempId);
      options.onError(e);
    });
}

export function runLocalTerminalSessionLaunch<TSession extends { id: string }>(options: {
  tempId: string;
  startLocal: () => Promise<{ data?: TSession | null | undefined }>;
  clearPending: (id: string) => void;
  onSuccess: (session: TSession) => void;
  onError: (error: unknown) => void;
}): void {
  options
    .startLocal()
    .then(({ data }) => {
      options.clearPending(options.tempId);
      if (!data) return;
      options.onSuccess(data);
    })
    .catch((e: unknown) => {
      options.onError(e);
    });
}

export function resetOptimisticAcpLaunchesForTests(): void {
  launchesByKey.clear();
}
